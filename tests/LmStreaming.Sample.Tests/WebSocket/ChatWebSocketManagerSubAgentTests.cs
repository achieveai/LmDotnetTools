using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;
using AchieveAi.LmDotnetTools.LmTestUtils;
using LmStreaming.Sample.WebSocket;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace LmStreaming.Sample.Tests.WebSocket;

/// <summary>
/// Tests for the focused sub-agent WebSocket handler (WI #194, Task 4):
/// <see cref="ChatWebSocketManager.HandleSubAgentConnectionAsync"/>. The handler streams a FOCUSED child sub-agent's live+replayed output to the client
/// (reusing the parent's <c>StreamMessagesToClientAsync</c>) and relays inbound text frames to the
/// child via <see cref="SubAgentManager.SendMessageAsync(string, string, bool, CancellationToken)"/>
/// in background mode. It never touches
/// the parent <c>/ws</c> handler or agent execution.
/// </summary>
public sealed class ChatWebSocketManagerSubAgentTests
{
    private const string ParentThreadId = "parent-thread";
    private const string TemplateName = "worker";

    [Fact]
    public async Task HandleSubAgentConnectionAsync_StreamsChildSubscribeAsyncOutput_ToClient()
    {
        // A child whose run stays alive (gated) while it has published two text messages, so the
        // handler's subscription replays + streams them; releasing the gate completes the run and
        // must produce the {"$type":"done"} sentinel.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "do work",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        // The two live child messages must reach the client (via replay of the in-flight run).
        await socket.WaitUntilAsync(
            () => socket.SentContains("chunk-one") && socket.SentContains("chunk-two"),
            testCts.Token
        );

        // Complete the child run; the handler must emit the done sentinel after RunCompletedMessage.
        gate.SetResult();
        await socket.WaitUntilAsync(() => socket.SentContains("\"$type\":\"done\""), testCts.Token);

        await testCts.CancelAsync();
        await handlerTask;

        socket.SentFrames.Should().Contain(f => f.Contains("chunk-one"));
        socket.SentFrames.Should().Contain(f => f.Contains("chunk-two"));
        socket.SentFrames.Should().Contain(f => f.Contains("\"$type\":\"done\""));
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_OnceTheChildHasTheTabsSubscriber_TellsTheTabToReadItsTranscriptAgain()
    {
        // #1033: a transcript_settled notice is one-shot and reaches only a registered subscriber, but the focus
        // tab's subscription registers lazily, after the socket opened - and the client reads the child's history
        // when the socket opens. A row that landed in between was announced to nobody. So the tab is told to read
        // again, once: and only after the child has the tab's subscriber, so a row saved later is announced live.
        const string settledType = "\"$type\":\"transcript_settled\"";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var agentId = ParseAgentId(
            await loop.SubAgentManager!.SpawnAsync(TemplateName, "do work", name: "alpha", runInBackground: true)
        );
        loop.SubAgentManager.TryGetAgent(agentId, out var child).Should().BeTrue();
        var childLoop = child.Should().BeAssignableTo<AchieveAi.LmDotnetTools.LmMultiTurn.MultiTurnAgentBase>().Subject;
        var subscribersBefore = childLoop.SubscriberCountForTests;

        var subscribersWhenTold = new List<int>();
        var socket = new FakeWebSocket();
        socket.OnSend = frame =>
        {
            if (frame.Contains(settledType, StringComparison.Ordinal))
            {
                subscribersWhenTold.Add(childLoop.SubscriberCountForTests);
            }
        };
        var manager = CreateManager(pool);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );
        await socket.WaitUntilAsync(() => socket.SentContains(settledType), testCts.Token);

        await testCts.CancelAsync();
        await handlerTask;
        gate.SetResult();

        var settled = socket.SentFrames.Where(f => f.Contains(settledType, StringComparison.Ordinal)).ToList();
        settled.Should().ContainSingle("the tab is told once per subscription");
        using var doc = JsonDocument.Parse(settled[0]);
        doc.RootElement.GetProperty("threadId")
            .GetString()
            .Should()
            .Be(AchieveAi.LmDotnetTools.LmCore.Models.SubAgentThreadIds.For(ParentThreadId, agentId));
        subscribersWhenTold
            .Should()
            .Equal(
                [subscribersBefore + 1],
                "the tab is told only once the child holds its subscriber, so no later notice can be missed"
            );
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_OnAChildBetweenInstances_TellsTheTabToReadAgainOnceTheReplacementHasItsSubscriber()
    {
        // #1033: the notice above follows the tab's first registration. A tab opened on a child between instances
        // (its loop released, or disposed by a restart) registers on no live loop, so that notice precedes every
        // subscription it will have, and a row saved before the replacement holds the tab's subscriber is announced
        // to nobody. The tab must be told again once the replacement holds it, on the same socket.
        const string settledType = "\"$type\":\"transcript_settled\"";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStore = new RecoveryHoldStore(new InMemoryConversationStore());
        await using var loop = CreateParentLoop(
            FirstRunAnswersThenBlocks(gate.Task),
            childStoreFactory: _ => childStore
        );
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var sam = loop.SubAgentManager!;
        StoreHold? recovery = null;

        try
        {
            var agentId = await SpawnSettledAndReleaseAsync(sam, testCts.Token);

            // The child's live instance, and how many subscribers it held, each time the tab was told.
            var told = new List<(IMultiTurnAgent? Live, int Subscribers)>();
            var socket = new FakeWebSocket();
            socket.OnSend = frame =>
            {
                if (frame.Contains(settledType, StringComparison.Ordinal))
                {
                    _ = sam.TryGetAgent(agentId, out var live);
                    lock (told)
                    {
                        told.Add((live, (live as MultiTurnAgentBase)?.SubscriberCountForTests ?? 0));
                    }
                }
            };
            var manager = CreateManager(pool);

            var handlerTask = manager.HandleSubAgentConnectionAsync(
                socket,
                ParentThreadId,
                agentId,
                mayReplayPersistedTranscript: true,
                mayWrite: true,
                testCts.Token
            );
            await socket.WaitUntilAsync(() => socket.SentContains(settledType), testCts.Token);

            // The follow-up rebuilds the child and swaps the replacement in, then reads the child's history before
            // it starts the replacement's run and the monitor's subscription. Held there, the replacement can have
            // no subscriber but the tab's.
            recovery = childStore.HoldNextMetadataLoad(ChildThreadId(sam, agentId));
            var followUp = sam.SendMessageAsync(agentId, "follow-up", runInBackground: true, testCts.Token);
            await recovery.Entered.Task.WaitAsync(testCts.Token);
            await socket.WaitUntilAsync(() => SettledFrames(socket) == 2, testCts.Token);
            recovery.Release.SetResult();
            _ = await followUp;
            await socket.WaitUntilAsync(() => socket.SentContains("chunk-two"), testCts.Token);

            sam.TryGetAgent(agentId, out var rebuilt).Should().BeTrue();
            rebuilt.Should().BeOfType<MultiTurnAgentLoop>("the follow-up rebuilt the released child");
            lock (told)
            {
                told.Should().HaveCount(2, "the tab is told once per subscription");
                told[0].Live.Should().NotBeOfType<MultiTurnAgentLoop>("the tab opened while the child had no loop");
                told[1].Live.Should().BeSameAs(rebuilt);
                told[1]
                    .Subscribers.Should()
                    .Be(1, "the tab is told again only once the replacement holds its subscriber");
            }

            await testCts.CancelAsync();
            await handlerTask;
        }
        finally
        {
            _ = recovery?.Release.TrySetResult();
            _ = gate.TrySetResult();
        }

        static int SettledFrames(FakeWebSocket socket) =>
            socket.SentFrames.Count(frame => frame.Contains(settledType, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_WhenTheReplacementsRunEndsBeforeTheTabFollowsIt_TellsTheTabToReadAgain()
    {
        // The follow-up swaps the replacement in before its run starts, but the tab reaches the replacement only
        // after a thread-pool hop, and a quick run can end inside it. Nothing replays a run that has ended, so its
        // reply never reaches the socket live. The tab is still told to read the transcript again once the
        // replacement holds its subscriber, and that transcript already holds the reply.
        const string settledType = "\"$type\":\"transcript_settled\"";
        var childStore = new InMemoryConversationStore();
        await using var loop = CreateParentLoop(
            () => new ScriptedSubAgentProvider((messages, ct) => EchoLastUserText(messages)),
            childStoreFactory: _ => childStore
        );
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var sam = loop.SubAgentManager!;
        var agentId = await SpawnSettledAndReleaseAsync(sam, testCts.Token);
        var childThreadId = ChildThreadId(sam, agentId);

        var replacementSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sam.AfterSettlingRunCompletionForTest = (state, completion) =>
        {
            if (state.AgentId == agentId)
            {
                _ = replacementSettled.TrySetResult();
            }

            return Task.CompletedTask;
        };
        // The tab gets the replacement only once the replacement's run has ended and settled.
        sam.FollowingReplacementForTest = _ => replacementSettled.Task.WaitAsync(testCts.Token);

        var socket = new FakeWebSocket();
        var handlerTask = CreateManager(pool)
            .HandleSubAgentConnectionAsync(
                socket,
                ParentThreadId,
                agentId,
                mayReplayPersistedTranscript: true,
                mayWrite: true,
                testCts.Token
            );
        await socket.WaitUntilAsync(() => socket.SentContains(settledType), testCts.Token);

        _ = await sam.SendMessageAsync(agentId, "follow-up", runInBackground: true, testCts.Token);
        await replacementSettled.Task.WaitAsync(testCts.Token);
        await socket.WaitUntilAsync(() => SettledFrames(socket) == 2, testCts.Token);

        socket
            .SentContains("echo: follow-up")
            .Should()
            .BeFalse("the run ended before the tab followed the replacement, and an ended run is not replayed");
        (await childStore.LoadMessagesAsync(childThreadId, testCts.Token))
            .Should()
            .Contain(
                row => row.MessageJson.Contains("echo: follow-up", StringComparison.Ordinal),
                "the transcript the tab is sent back to already holds the reply"
            );

        await testCts.CancelAsync();
        await handlerTask;

        static int SettledFrames(FakeWebSocket socket) =>
            socket.SentFrames.Count(frame => frame.Contains(settledType, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_WhenTheSocketDiesAtTheReplacementsNotice_EndsLikeAnyClosedSocket()
    {
        // The replacement's notice goes out while that subscription's first pull is still waiting, and an async
        // iterator refuses to be disposed in the middle of a pull. A socket that dies right at that notice stops the
        // pump there, and the stream is disposed: that must end the connection as a closed socket does, not as a
        // failed stream, and the replacement must not keep the tab's subscriber.
        const string settledType = "\"$type\":\"transcript_settled\"";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStore = new RecoveryHoldStore(new InMemoryConversationStore());
        await using var loop = CreateParentLoop(
            FirstRunAnswersThenBlocks(gate.Task),
            childStoreFactory: _ => childStore
        );
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var sam = loop.SubAgentManager!;
        StoreHold? recovery = null;

        try
        {
            var agentId = await SpawnSettledAndReleaseAsync(sam, testCts.Token);
            var capture = new CapturingLogger<ChatWebSocketManager>();
            var manager = CreateManager(pool, capture);
            var socket = new FakeWebSocket();

            var handlerTask = manager.HandleSubAgentConnectionAsync(
                socket,
                ParentThreadId,
                agentId,
                mayReplayPersistedTranscript: true,
                mayWrite: true,
                testCts.Token
            );
            await socket.WaitUntilAsync(() => socket.SentContains(settledType), testCts.Token);
            socket.Abort();

            // Held where the replacement is in but its run and monitor have not started, so any subscriber it holds
            // is the tab's.
            recovery = childStore.HoldNextMetadataLoad(ChildThreadId(sam, agentId));
            var followUp = sam.SendMessageAsync(agentId, "follow-up", runInBackground: true, testCts.Token);
            await recovery.Entered.Task.WaitAsync(testCts.Token);

            // The pump's first frame after the abort is the replacement's notice: it fails to send, the pump stops,
            // and the connection ends by itself.
            await handlerTask.WaitAsync(testCts.Token);

            capture
                .Entries.Should()
                .NotContain(entry => entry.Contains("focus stream failed", StringComparison.Ordinal));
            sam.TryGetAgent(agentId, out var rebuilt).Should().BeTrue();
            rebuilt
                .Should()
                .BeOfType<MultiTurnAgentLoop>()
                .Which.SubscriberCountForTests.Should()
                .Be(0, "the stopped stream let go of the replacement");

            recovery.Release.SetResult();
            _ = await followUp;
        }
        finally
        {
            _ = recovery?.Release.TrySetResult();
            _ = gate.TrySetResult();
        }
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_RelaysInboundTextFrame_ToSendMessageAsync_InBackgroundMode()
    {
        // The child's first (spawn) run blocks forever, so the child stays long-running. Two inbound
        // frames are relayed while that run is in flight: because relaying uses background mode, the
        // receive loop must NOT block on the first SendMessageAsync — it must go on to read the second
        // frame. We prove this by observing that BOTH frames were dequeued from the socket while the
        // child run is still blocked. We then release the block and confirm the child actually received
        // the relayed prompts (the injected user messages surface as input to the provider).
        var firstRunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingSubAgentProvider(firstRunGate.Task, blockOnPromptText: "seed-task");

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "seed-task",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);

        // The spawn run must be in flight (blocked) before we relay.
        await provider.WaitUntilAsync(() => provider.ReceivedContains("seed-task"), TimeSpan.FromSeconds(30));

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("relayed-one")));
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("relayed-two")));
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        // Non-blocking proof: both frames are read even though the child's first run is still blocked.
        await socket.WaitUntilAsync(() => socket.ReceivedFrameCount >= 2, testCts.Token);
        firstRunGate.Task.IsCompleted.Should().BeFalse("the child's first run must still be in flight");

        // Now let the child drain: the relayed prompts must reach the provider (child received input).
        firstRunGate.SetResult();
        await provider.WaitUntilAsync(
            () => provider.ReceivedContains("relayed-one") && provider.ReceivedContains("relayed-two"),
            TimeSpan.FromSeconds(30)
        );

        await testCts.CancelAsync();
        await handlerTask;

        provider.ReceivedPrompts.Should().Contain("relayed-one");
        provider.ReceivedPrompts.Should().Contain("relayed-two");
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_KeepsStreamOpen_WhenRelayThrows()
    {
        // A relay can fail per-frame after the socket is open: the focused child's lifetime is
        // independent, so a restart can throw (e.g. its provider fails to recreate). Such a failure
        // must be isolated to the frame — it must NOT tear down the whole presentation-only view.
        // The child's FIRST run completes immediately; the SECOND provider creation (triggered by the
        // relay's restart of the finished child) throws. We prove the receive loop survives by
        // observing it goes on to read a SECOND frame after the throwing relay.
        var creation = 0;
        Func<IStreamingAgent> factory = () =>
        {
            var call = Interlocked.Increment(ref creation);
            if (call == 1)
            {
                return new ScriptedSubAgentProvider((messages, ct) => OneMessageThenComplete());
            }

            throw new InvalidOperationException("provider recreation failed");
        };

        await using var loop = CreateParentLoop(factory);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "do work",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);

        // Ensure the first run has finished so the relay takes the (throwing) restart path.
        _ = await loop.SubAgentManager!.ObserveCompletionAsync(agentId, testCts.Token);

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("relayed-one")));
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("relayed-two")));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        // Both frames are read: the first relay throws (restart recreation fails) but is isolated, so
        // the loop stays alive and reads the second frame instead of faulting the connection.
        await socket.WaitUntilAsync(() => socket.ReceivedFrameCount >= 2, testCts.Token);
        handlerTask.IsCompleted.Should().BeFalse("an isolated relay failure must not end the connection");

        await testCts.CancelAsync();
        await handlerTask;
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_SendsStructuredError_WhenAgentIdUnknown()
    {
        var provider = new ScriptedSubAgentProvider((messages, ct) => EmptyStream());
        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            "does-not-exist",
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        socket.SentFrames.Should().ContainSingle();
        var frame = socket.SentFrames[0];
        frame.Should().Contain("\"code\":\"subagent_unavailable\"");
        frame.Should().Contain("does-not-exist");
        socket.CloseAsyncCalled.Should().BeTrue("the socket must be closed after the structured error");
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_ReplaysPersistedHistory_WhenNoLiveStreamButHistoryExists()
    {
        // A COMPLETED sub-agent whose parent loop was evicted from the pool (app restart / conversation
        // aged out) resolves NO live stream, but its transcript persists under "subagent-{agentId}" and
        // the client renders that history from REST. Instead of the scary "unavailable" error, the handler
        // must settle the client with the done sentinel and hold the read-only socket OPEN so the persisted
        // transcript replays. (Approach C: the socket carries NO content — the transcript comes from REST —
        // so there is no merge-key/duplicate-pill risk.)
        const string agentId = "completed-child";
        var threadId = $"subagent-{agentId}";
        var store = new InMemoryConversationStore();
        await store.AppendMessagesAsync(
            threadId,
            [
                MessagePersistenceConverter.ToPersistedMessage(
                    new TextMessage { Role = Role.Assistant, Text = "persisted-answer" },
                    threadId,
                    runId: "run-1"
                ),
            ]
        );

        // A parent loop IS registered (so the first resolution branch runs), but agentId was never spawned,
        // so no live stream resolves and the handler falls through to the persisted-history branch.
        var provider = new ScriptedSubAgentProvider((messages, ct) => EmptyStream());
        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var manager = CreateManager(pool, store: store);
        var socket = new FakeWebSocket();
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        // The handler settles the client with the done sentinel and does NOT surface an unavailable error.
        await socket.WaitUntilAsync(() => socket.SentContains("\"$type\":\"done\""), testCts.Token);
        socket
            .SentContains("subagent_unavailable")
            .Should()
            .BeFalse("a persisted transcript must replay read-only, not surface an error");
        handlerTask.IsCompleted.Should().BeFalse("the read-only replay socket stays open until the client disconnects");
        socket.CloseAsyncCalled.Should().BeFalse("the server must not close a read-only replay socket");

        // Client disconnect (here: shutdown) tears the read-only socket down cleanly.
        await testCts.CancelAsync();
        await handlerTask;
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_RebuildsAnUnloadedParent_SoItsFinishedSubAgentAnswersAgain()
    {
        // #868: after the parent conversation was unloaded, the sub-agent tab found no pooled parent and
        // fell to the read-only replay, so the user could no longer talk to the finished sub-agent.
        var (store, pool, agentId, mode) = await UnloadedParentWithAFinishedSubAgentAsync();
        await using var ownedPool = pool;

        var modeStore = new LmStreaming.Sample.Tests.Services.InMemoryChatModeStoreFake();
        modeStore.Seed(mode);
        var manager = new ChatWebSocketManager(
            pool,
            new WebSocketConnectionRegistry(),
            new LmStreaming.Sample.Services.WorkflowRunRegistry(),
            new PendingAuthCoordinator(
                Mock.Of<IAuthEventNotifier>(),
                new AuthOptions(),
                NullLogger<PendingAuthCoordinator>.Instance
            ),
            store,
            new LmStreaming.Sample.Tests.Services.NoOpSandboxEnvApplier(),
            NullLogger<ChatWebSocketManager>.Instance,
            modeStore
        );
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("follow-up")));
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        await socket.WaitUntilAsync(() => socket.SentContains("echo: follow-up"), testCts.Token);
        pool.HasAgent(ParentThreadId).Should().BeTrue("the tab put the unloaded parent back in the pool");

        await testCts.CancelAsync();
        await handlerTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleSubAgentConnectionAsync_WhenTheUnloadedParentCannotBeRebuilt_ReplaysAndRefusesFollowUps(
        bool modeStoreThrows
    )
    {
        // A rebuild that fails - the mode store throws, or no mode resolves - leaves the tab on the
        // read-only replay it had before #868. This caller may write the parent, yet its follow-up gets a
        // read_only refusal there (a known limit); it is not silently dropped.
        var (store, pool, agentId, _) = await UnloadedParentWithAFinishedSubAgentAsync();
        await using var ownedPool = pool;
        var modeStore = new Mock<LmStreaming.Sample.Persistence.IChatModeStore>();
        if (modeStoreThrows)
        {
            _ = modeStore
                .Setup(m => m.GetModeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("the mode store is down"));
        }
        else
        {
            _ = modeStore
                .Setup(m => m.GetModeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((LmStreaming.Sample.Models.ChatMode?)null);
        }

        var manager = new ChatWebSocketManager(
            pool,
            new WebSocketConnectionRegistry(),
            new LmStreaming.Sample.Services.WorkflowRunRegistry(),
            new PendingAuthCoordinator(
                Mock.Of<IAuthEventNotifier>(),
                new AuthOptions(),
                NullLogger<PendingAuthCoordinator>.Instance
            ),
            store,
            new LmStreaming.Sample.Tests.Services.NoOpSandboxEnvApplier(),
            NullLogger<ChatWebSocketManager>.Instance,
            modeStore.Object
        );
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("follow-up")));
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        await socket.WaitUntilAsync(() => socket.SentContains("\"code\":\"read_only\""), testCts.Token);
        socket.SentContains("\"$type\":\"done\"").Should().BeTrue("the tab replays the persisted transcript");
        socket.SentContains("echo: follow-up").Should().BeFalse("nothing reached the sub-agent");
        pool.HasAgent(ParentThreadId).Should().BeFalse("the parent was not rebuilt");
        handlerTask.IsCompleted.Should().BeFalse("the replay socket stays open");

        await testCts.CancelAsync();
        await handlerTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleSubAgentConnectionAsync_OnAnUnloadedParentADeleteHolds_RefusesAWriterAndReplaysForAReader(
        bool mayWrite
    )
    {
        // #1001: while a conversation delete holds the parent closed, a writer's tab cannot rebuild it. It gets the
        // refusal the parent's own socket gets and closes, not the done sentinel of a replay it could write from. A
        // reader never rebuilds, so it keeps the read-only replay.
        var (store, pool, agentId, mode) = await UnloadedParentWithAFinishedSubAgentAsync();
        await using var ownedPool = pool;
        using var hold = pool.TryHoldAdmissionWhileNotPooled(ParentThreadId, () => { });
        hold.Should().NotBeNull();

        var modeStore = new LmStreaming.Sample.Tests.Services.InMemoryChatModeStoreFake();
        modeStore.Seed(mode);
        var registry = new WebSocketConnectionRegistry();
        var manager = new ChatWebSocketManager(
            pool,
            registry,
            new LmStreaming.Sample.Services.WorkflowRunRegistry(),
            new PendingAuthCoordinator(
                Mock.Of<IAuthEventNotifier>(),
                new AuthOptions(),
                NullLogger<PendingAuthCoordinator>.Instance
            ),
            store,
            new LmStreaming.Sample.Tests.Services.NoOpSandboxEnvApplier(),
            NullLogger<ChatWebSocketManager>.Instance,
            modeStore
        );
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("follow-up")));
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: mayWrite,
            testCts.Token
        );

        if (mayWrite)
        {
            await handlerTask.WaitAsync(testCts.Token);
            socket
                .SentFrames.Should()
                .ContainSingle(frame => frame.Contains("\"code\":\"conversation_delete_in_progress\""))
                .Which.Should()
                .Contain("\"$type\":\"error\"");
            socket.SentContains("\"$type\":\"done\"").Should().BeFalse("a writer is refused, not sent to a replay");
            socket.LastCloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
            socket.LastCloseStatusDescription.Should().Be("Conversation delete in progress");
            registry.Snapshot().Should().BeEmpty("the refused writer's connection is unregistered");
        }
        else
        {
            await socket.WaitUntilAsync(() => socket.SentContains("\"code\":\"read_only\""), testCts.Token);
            socket.SentContains("\"$type\":\"done\"").Should().BeTrue("a reader keeps the read-only replay");
            socket.SentContains("conversation_delete_in_progress").Should().BeFalse();
            handlerTask.IsCompleted.Should().BeFalse("the replay socket stays open");
            await testCts.CancelAsync();
            await handlerTask;
        }

        socket.SentContains("echo: follow-up").Should().BeFalse("nothing reached the sub-agent");
        pool.HasAgent(ParentThreadId).Should().BeFalse("no agent is built on a held parent");
    }

    [Fact]
    public async Task HandleSubAgentConnectionAsync_WaitsForAPooledParentStillRestoringItsSubAgents()
    {
        // The parent is back in the pool but its startup has not registered "alpha" yet. The tab waits for
        // that startup rather than falling to the read-only replay.
        const string readOnly = "\"code\":\"read_only\"";
        GatedListingStore? gated = null;
        var (store, pool, agentId, mode) = await UnloadedParentWithAFinishedSubAgentAsync(inner =>
            gated = new GatedListingStore(inner)
        );
        await using var ownedPool = pool;
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var parent = (MultiTurnAgentLoop)pool.GetOrCreateAgent(ParentThreadId, mode);
        await gated!.ListingEntered.Task.WaitAsync(testCts.Token);

        var modeStore = new LmStreaming.Sample.Tests.Services.InMemoryChatModeStoreFake();
        modeStore.Seed(mode);
        var manager = new ChatWebSocketManager(
            pool,
            new WebSocketConnectionRegistry(),
            new LmStreaming.Sample.Services.WorkflowRunRegistry(),
            new PendingAuthCoordinator(
                Mock.Of<IAuthEventNotifier>(),
                new AuthOptions(),
                NullLogger<PendingAuthCoordinator>.Instance
            ),
            store,
            new LmStreaming.Sample.Tests.Services.NoOpSandboxEnvApplier(),
            NullLogger<ChatWebSocketManager>.Instance,
            modeStore
        );
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("follow-up")));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );
        // The handler has no observable point while it waits, so the startup is released on a short timer.
        _ = Task.Delay(TimeSpan.FromMilliseconds(300), testCts.Token)
            .ContinueWith(_ => gated.Release(), TaskScheduler.Default);

        // The follow-up rebuilds the finished child. Its reply reaches the tab live, or, when the rebuilt child's run
        // ends before the tab follows it, through the transcript the replacement's settled notice sends the tab back
        // to (see WhenTheReplacementsRunEndsBeforeTheTabFollowsIt).
        await socket.WaitUntilAsync(
            () => socket.SentContains("echo: follow-up") || SettledFrames(socket) >= 2 || socket.SentContains(readOnly),
            testCts.Token
        );
        socket.SentContains(readOnly).Should().BeFalse("the tab reached the live sub-agent");
        var childThreadId = ChildThreadId(parent.SubAgentManager!, agentId);
        await Wait.UntilAsync(
            async () =>
                (await store.LoadMessagesAsync(childThreadId, testCts.Token)).Any(row =>
                    row.MessageJson.Contains("echo: follow-up", StringComparison.Ordinal)
                ),
            "the follow-up's reply is in the child's transcript"
        );
        socket.SentContains(readOnly).Should().BeFalse("the tab never fell to the read-only replay");

        await testCts.CancelAsync();
        await handlerTask;

        static int SettledFrames(FakeWebSocket socket) =>
            socket.SentFrames.Count(frame =>
                frame.Contains("\"$type\":\"transcript_settled\"", StringComparison.Ordinal)
            );
    }

    /// <summary>
    /// A pooled parent that spawned sub-agent "alpha", saw it finish, and was then unloaded as idle.
    /// The caller disposes the pool. <paramref name="subAgentStoreAfterUnload"/>, when given, wraps the
    /// store the next pooled parent lists and restores its sub-agents through.
    /// </summary>
    private static async Task<(
        InMemoryConversationStore Store,
        MultiTurnAgentPool Pool,
        string AgentId,
        LmStreaming.Sample.Models.ChatMode Mode
    )> UnloadedParentWithAFinishedSubAgentAsync(
        Func<InMemoryConversationStore, IConversationStore>? subAgentStoreAfterUnload = null
    )
    {
        var store = new InMemoryConversationStore();
        IConversationStore subAgentStore = store;
        var child = new ScriptedSubAgentProvider((messages, ct) => EchoLastUserText(messages));
        var options = new SubAgentOptions
        {
            Templates = new Dictionary<string, SubAgentTemplate>
            {
                [TemplateName] = new SubAgentTemplate
                {
                    Name = TemplateName,
                    SystemPrompt = "You are a worker.",
                    AgentFactory = () => child,
                },
            },
            DefaultConversationStoreFactory = _ => subAgentStore,
        };
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var pool = new MultiTurnAgentPool(
            (threadId, _, _) =>
                new MultiTurnAgentPool.AgentCreationResult(
                    new MultiTurnAgentLoop(
                        new ScriptedSubAgentProvider((messages, ct) => EmptyStream()),
                        new FunctionRegistry(),
                        threadId,
                        store: store,
                        subAgentOptions: options
                    )
                ),
            NullLogger<MultiTurnAgentPool>.Instance
        )
        {
            TimeProvider = time,
        };
        var mode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var first = (MultiTurnAgentLoop)pool.GetOrCreateAgent(ParentThreadId, mode);
        await foreach (
            var _ in first.ExecuteRunAsync(new UserInput([new TextMessage { Text = "hi", Role = Role.User }]))
        ) { }

        // The spawn returns before the run's completion side effects end, and until they do the parent is
        // not idle.
        SubAgentState? finished = null;
        first.SubAgentManager!.AfterSettlingRunCompletionForTest = (state, _) =>
        {
            finished ??= state;
            return Task.CompletedTask;
        };
        (await first.SubAgentManager.SpawnAsync(TemplateName, "seed-task", name: "alpha"))
            .Should()
            .Be("echo: seed-task");
        var agentId = first.SubAgentManager.ListAgents().Single().AgentId;
        await Wait.UntilAsync(
            async () =>
                finished is { IsSettled: true }
                && !await first.HasLiveWorkAsync()
                && !pool.IsRunInProgress(ParentThreadId)
                && pool.GetOutstandingInputCountForTest(ParentThreadId) == 0,
            "the parent and its sub-agent have settled"
        );
        time.Advance(TimeSpan.FromHours(1));
        (await pool.UnloadIdleAgentsAsync(TimeSpan.FromMinutes(5))).Should().Be(1);
        subAgentStore = subAgentStoreAfterUnload?.Invoke(store) ?? store;
        return (store, pool, agentId, mode);
    }

    /// <summary>
    /// Forwards everything to <c>inner</c>, but holds the sub-agent transcript listing a starting parent
    /// restores from until <see cref="Release"/>.
    /// </summary>
    private sealed class GatedListingStore(InMemoryConversationStore inner)
        : IConversationStore,
            IConversationThreadIdLookupStore
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Fires once the listing has been entered and is parked on the gate.</summary>
        public TaskCompletionSource ListingEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.TrySetResult();

        public async Task<IReadOnlyList<string>> ListThreadIdsByPrefixAsync(
            string prefix,
            CancellationToken ct = default
        )
        {
            _ = ListingEntered.TrySetResult();
            await _gate.Task.WaitAsync(ct);
            return await ConversationThreadIdLookup.ListThreadIdsByPrefixAsync(inner, prefix, ct);
        }

        public Task AppendMessagesAsync(
            string threadId,
            IReadOnlyList<PersistedMessage> messages,
            CancellationToken ct = default
        ) => inner.AppendMessagesAsync(threadId, messages, ct);

        public Task<IReadOnlyList<PersistedMessage>> LoadMessagesAsync(
            string threadId,
            CancellationToken ct = default
        ) => inner.LoadMessagesAsync(threadId, ct);

        public Task ReplaceMessageAsync(
            string threadId,
            PersistedMessage replacement,
            CancellationToken ct = default
        ) => inner.ReplaceMessageAsync(threadId, replacement, ct);

        public Task SaveMetadataAsync(string threadId, ThreadMetadata metadata, CancellationToken ct = default) =>
            inner.SaveMetadataAsync(threadId, metadata, ct);

        public Task<ThreadMetadata?> LoadMetadataAsync(string threadId, CancellationToken ct = default) =>
            inner.LoadMetadataAsync(threadId, ct);

        public Task UpdateMetadataAsync(
            string threadId,
            Func<ThreadMetadata?, ThreadMetadata> update,
            CancellationToken ct = default
        ) => inner.UpdateMetadataAsync(threadId, update, ct);

        public Task DeleteThreadAsync(string threadId, CancellationToken ct = default) =>
            inner.DeleteThreadAsync(threadId, ct);

        public Task<IReadOnlyList<ThreadMetadata>> ListThreadsAsync(
            int limit = 50,
            int offset = 0,
            ConversationListOptions? options = null,
            CancellationToken ct = default
        ) => inner.ListThreadsAsync(limit, offset, options, ct);
    }

    // ----- shared bounded receive pump (PR #209 findings #4/#5/#9/#10) -----

    [Fact]
    public async Task ReceivePump_AssemblesMessageSplitAcrossFragments()
    {
        // A single logical message delivered as two text fragments must be assembled and relayed whole.
        var firstRunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingSubAgentProvider(firstRunGate.Task, blockOnPromptText: "seed-task");

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "seed-task",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);
        await provider.WaitUntilAsync(() => provider.ReceivedContains("seed-task"), TimeSpan.FromSeconds(30));

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ChatRequest("split-message")));
        var mid = bytes.Length / 2;
        socket.EnqueueTextFragment(bytes[..mid], endOfMessage: false);
        socket.EnqueueTextFragment(bytes[mid..], endOfMessage: true);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );
        firstRunGate.SetResult();
        await provider.WaitUntilAsync(() => provider.ReceivedContains("split-message"), TimeSpan.FromSeconds(30));

        await testCts.CancelAsync();
        await handlerTask;

        provider.ReceivedPrompts.Should().Contain("split-message");
    }

    [Fact]
    public async Task ReceivePump_DoesNotCorruptMultiByteChar_SplitAcrossFragmentBoundary()
    {
        // A 4-byte UTF-8 char (🚀) split mid-sequence across a fragment boundary must survive: the pump
        // must accumulate raw bytes and decode ONCE at end-of-message (per-fragment decode corrupts it).
        var firstRunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingSubAgentProvider(firstRunGate.Task, blockOnPromptText: "seed-task");

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "seed-task",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);
        await provider.WaitUntilAsync(() => provider.ReceivedContains("seed-task"), TimeSpan.FromSeconds(30));

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        const string payload = "AB🚀CD";
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ChatRequest(payload)));
        var rocketStart = Array.IndexOf(bytes, (byte)0xF0);
        var split = rocketStart + 2; // Split INSIDE the 4-byte 🚀 sequence.
        socket.EnqueueTextFragment(bytes[..split], endOfMessage: false);
        socket.EnqueueTextFragment(bytes[split..], endOfMessage: true);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );
        firstRunGate.SetResult();
        await provider.WaitUntilAsync(() => provider.ReceivedContains(payload), TimeSpan.FromSeconds(30));

        await testCts.CancelAsync();
        await handlerTask;

        provider.ReceivedPrompts.Should().Contain(payload);
    }

    [Fact]
    public async Task ReceivePump_ClosesWithMessageTooBig_WhenMessageExceedsLimit()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "do work",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);

        var manager = CreateManager(pool);
        manager.MaxInboundMessageBytes = 16;
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(
            JsonSerializer.Serialize(new ChatRequest("this-message-is-far-larger-than-the-configured-limit"))
        );
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );
        await handlerTask;

        socket.LastCloseStatus.Should().Be(WebSocketCloseStatus.MessageTooBig);
        gate.SetResult();
    }

    [Fact]
    public async Task ReceivePump_RejectsBinaryFrame_WithInvalidMessageType()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "do work",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        socket.EnqueueBinaryFrame([0x01, 0x02, 0x03, 0x04]);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );
        await handlerTask;

        socket.LastCloseStatus.Should().Be(WebSocketCloseStatus.InvalidMessageType);
        gate.SetResult();
    }

    [Fact]
    public async Task ReceivePump_ClosesOnAssemblyDeadline_WhenPartialMessageStalls()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "do work",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);

        var manager = CreateManager(pool);
        manager.InboundAssemblyDeadline = TimeSpan.FromMilliseconds(200);
        var socket = new FakeWebSocket();
        // A partial fragment that never completes (no EndOfMessage) must trip the assembly deadline.
        socket.EnqueueTextFragment(Encoding.UTF8.GetBytes("{\"message\":\"partial"), endOfMessage: false);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );
        await handlerTask;

        socket.LastCloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
        gate.SetResult();
    }

    [Fact]
    public async Task ReceivePump_DoesNotCloseIdleConnection_WhenNoFragmentArrives()
    {
        // The assembly deadline must apply ONLY while assembling a partial message — an idle connection
        // simply waiting for the user's next message must never be closed.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "do work",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);

        var manager = CreateManager(pool);
        manager.InboundAssemblyDeadline = TimeSpan.FromMilliseconds(200);
        var socket = new FakeWebSocket(); // No frames enqueued: the connection stays idle.
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        // Wait well past the assembly deadline; an idle wait must NOT close the socket.
        await Task.Delay(TimeSpan.FromMilliseconds(700), testCts.Token);
        socket.CloseAsyncCalled.Should().BeFalse("an idle connection must not be closed by the assembly deadline");
        handlerTask.IsCompleted.Should().BeFalse("an idle connection must stay open");

        await testCts.CancelAsync();
        await handlerTask;
        gate.SetResult();
    }

    [Fact]
    public async Task ReceivePump_NeverLogsPromptBody_OnSubAgentRelayPath()
    {
        // EUII: the sub-agent relay path must log only content-free metadata, never the prompt body.
        const string sentinel = "SENTINEL-SECRET-9f83c2a1-prompt-body";
        var firstRunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingSubAgentProvider(firstRunGate.Task, blockOnPromptText: "seed-task");

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "seed-task",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);
        await provider.WaitUntilAsync(() => provider.ReceivedContains("seed-task"), TimeSpan.FromSeconds(30));

        var capture = new CapturingLogger<ChatWebSocketManager>();
        var manager = CreateManager(pool, capture);
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest(sentinel)));
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );
        firstRunGate.SetResult();
        await provider.WaitUntilAsync(() => provider.ReceivedContains(sentinel), TimeSpan.FromSeconds(30));

        await testCts.CancelAsync();
        await handlerTask;

        capture
            .Entries.Should()
            .NotContain(
                e => e.Contains(sentinel, StringComparison.Ordinal),
                "the relay path must never log the prompt body"
            );
    }

    [Fact]
    public async Task ReceivePump_SendsStructuredRelayError_WhenRelayFailsTransiently_AndKeepsLoopAlive()
    {
        // A transient relay failure must surface a structured, correlated error frame to the client
        // (input is not silently lost) while the receive loop stays alive for subsequent frames.
        // Deterministic transient failure: with a SINGLE concurrency slot, restarting a FINISHED child
        // cannot acquire a slot (held by a second, still-running child), so SendMessageAsync throws
        // InvalidOperationException synchronously — a transient failure the relay must not swallow.
        var betaGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = 0;
        Func<IStreamingAgent> factory = () =>
        {
            var call = Interlocked.Increment(ref creation);
            return call == 1
                ? new ScriptedSubAgentProvider((messages, ct) => OneMessageThenComplete())
                : new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(betaGate.Task, ct));
        };

        await using var loop = CreateParentLoop(factory, maxConcurrent: 1);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            TemplateName,
            "do work",
            name: "alpha",
            runInBackground: true
        );
        var agentId = ParseAgentId(spawnJson);
        _ = await loop.SubAgentManager!.ObserveCompletionAsync(agentId, testCts.Token);

        // A second child holds the single concurrency slot so alpha's restart cannot acquire one.
        _ = await loop.SubAgentManager!.SpawnAsync(TemplateName, "hold-slot", name: "beta", runInBackground: true);

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("relayed-one")));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        // A structured relay_failed error frame must reach the client (not silent) ...
        await socket.WaitUntilAsync(() => socket.SentContains("\"code\":\"relay_failed\""), testCts.Token);
        // ... and the connection must stay open (the receive loop was not torn down).
        handlerTask.IsCompleted.Should().BeFalse("a transient relay failure must not end the connection");

        var frame = socket.SentFrames.First(f => f.Contains("\"code\":\"relay_failed\"", StringComparison.Ordinal));
        frame.Should().Contain("\"$type\":\"error\"");
        frame.Should().Contain(agentId);

        await testCts.CancelAsync();
        betaGate.SetResult();
        await handlerTask;
    }

    [Fact]
    public async Task ReceivePump_RelayFailedFrame_EchoesTheClientMessageIdOfTheMessageThatFailed()
    {
        // Each relay_failed frame names the message it is about, by the id the client gave it, so the
        // client can put that exact message back in the composer. A message sent without an id (an older
        // client) gets a frame without one. Same deterministic failure as the test above: the single
        // concurrency slot is held by a second child, so restarting the finished one throws.
        var betaGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = 0;
        Func<IStreamingAgent> factory = () =>
        {
            var call = Interlocked.Increment(ref creation);
            return call == 1
                ? new ScriptedSubAgentProvider((messages, ct) => OneMessageThenComplete())
                : new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(betaGate.Task, ct));
        };

        await using var loop = CreateParentLoop(factory, maxConcurrent: 1);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var agentId = ParseAgentId(
            await loop.SubAgentManager!.SpawnAsync(TemplateName, "do work", name: "alpha", runInBackground: true)
        );
        _ = await loop.SubAgentManager!.ObserveCompletionAsync(agentId, testCts.Token);
        _ = await loop.SubAgentManager!.SpawnAsync(TemplateName, "hold-slot", name: "beta", runInBackground: true);

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("relayed-one", "local-user-1")));
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("relayed-two")));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: true,
            testCts.Token
        );

        await socket.WaitUntilAsync(() => ErrorFrames(socket, "relay_failed").Count >= 2, testCts.Token);

        ErrorFrames(socket, "relay_failed")
            .Select(EchoedClientMessageId)
            .Should()
            .Equal(["local-user-1", null], "each frame names its own message, and only when it had an id");

        await testCts.CancelAsync();
        betaGate.SetResult();
        await handlerTask;
    }

    [Fact]
    public async Task ReadOnlyTab_RefusalFrame_EchoesTheClientMessageIdOfTheRefusedMessage()
    {
        // A caller who may not write the parent gets every message refused as read_only. The refusal
        // names the refused message by its client id, and has no id when the message had none.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        var agentId = ParseAgentId(
            await loop.SubAgentManager!.SpawnAsync(TemplateName, "do work", name: "alpha", runInBackground: true)
        );

        var manager = CreateManager(pool);
        var socket = new FakeWebSocket();
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("refused-one", "local-user-7")));
        socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("refused-two")));
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var handlerTask = manager.HandleSubAgentConnectionAsync(
            socket,
            ParentThreadId,
            agentId,
            mayReplayPersistedTranscript: true,
            mayWrite: false,
            testCts.Token
        );

        await socket.WaitUntilAsync(() => ErrorFrames(socket, "read_only").Count >= 2, testCts.Token);

        ErrorFrames(socket, "read_only")
            .Select(EchoedClientMessageId)
            .Should()
            .Equal(["local-user-7", null], "each refusal names its own message, and only when it had an id");

        await testCts.CancelAsync();
        gate.SetResult();
        await handlerTask;
    }

    /// <summary>The error frames with this code that the socket sent, in order.</summary>
    [Fact]
    public async Task ReceivePump_AMessageTheChildRefusesWhileItsStoreIsBehind_GetsTheStoreErrorFrameWithItsId()
    {
        // The focused child refuses new input while its store is not saving its transcript (#1038). That
        // refusal used to reach the relay's catch-all and came back as relay_failed, so the client never saw
        // transcript_store_unresponsive. It gets the conversation socket's own frame, and the socket stays open.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStore = new AppendHoldStore(new InMemoryConversationStore());
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider, childStoreFactory: _ => childStore);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var agentId = ParseAgentId(
                await loop.SubAgentManager!.SpawnAsync(TemplateName, "do work", name: "alpha", runInBackground: true)
            );
            await childStore.FirstHeld.WaitAsync(testCts.Token);
            loop.SubAgentManager!.TryGetAgent(agentId, out var child).Should().BeTrue();
            ((MultiTurnAgentBase)child!).MaxUnsavedRows = 1;

            var manager = CreateManager(pool);
            var socket = new FakeWebSocket();
            socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("refused", "local-user-1")));

            var handlerTask = manager.HandleSubAgentConnectionAsync(
                socket,
                ParentThreadId,
                agentId,
                mayReplayPersistedTranscript: true,
                mayWrite: true,
                testCts.Token
            );

            await socket.WaitUntilAsync(() => socket.SentContains("\"$type\":\"error\""), testCts.Token);
            ErrorFrames(socket, "transcript_store_unresponsive")
                .Select(EchoedClientMessageId)
                .Should()
                .Equal(["local-user-1"], "the refusal names the message it refused");
            ErrorFrames(socket, "relay_failed").Should().BeEmpty();
            handlerTask.IsCompleted.Should().BeFalse("a refused message does not end the connection");

            await testCts.CancelAsync();
            gate.SetResult();
            await handlerTask;
        }
        finally
        {
            childStore.Release();
            _ = gate.TrySetResult();
        }
    }

    [Fact]
    public async Task ReceivePump_ARefusalForAChildFocusedByAMultiLineName_LogsItsWarningOnOneLine()
    {
        // The focus names its child by the client's own query value, which can be the child's name, and a name can
        // hold a line break. The refusal warning logged it verbatim, so the console showed a second line that looked
        // like the host's own. The frame, its code and the open socket are unchanged.
        const string multiLineName = "alpha\nwarn: Host forged this line";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStore = new AppendHoldStore(new InMemoryConversationStore());
        var provider = new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate.Task, ct));

        await using var loop = CreateParentLoop(() => provider, childStoreFactory: _ => childStore);
        await using var pool = CreatePoolReturning(loop);
        RegisterParent(pool);

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            _ = await loop.SubAgentManager!.SpawnAsync(
                TemplateName,
                "do work",
                name: multiLineName,
                runInBackground: true
            );
            await childStore.FirstHeld.WaitAsync(testCts.Token);
            loop.SubAgentManager!.TryGetAgent(multiLineName, out var child).Should().BeTrue();
            ((MultiTurnAgentBase)child!).MaxUnsavedRows = 1;

            var capture = new CapturingLogger<ChatWebSocketManager>();
            var manager = CreateManager(pool, capture);
            var socket = new FakeWebSocket();
            socket.EnqueueTextFrame(JsonSerializer.Serialize(new ChatRequest("refused", "local-user-1")));

            var handlerTask = manager.HandleSubAgentConnectionAsync(
                socket,
                ParentThreadId,
                multiLineName,
                mayReplayPersistedTranscript: true,
                mayWrite: true,
                testCts.Token
            );

            await socket.WaitUntilAsync(() => socket.SentContains("\"$type\":\"error\""), testCts.Token);
            ErrorFrames(socket, "transcript_store_unresponsive")
                .Select(EchoedClientMessageId)
                .Should()
                .Equal(["local-user-1"], "the refusal is answered as before");
            capture
                .Entries.Where(entry => entry.Contains("transcript rows are waiting", StringComparison.Ordinal))
                .Should()
                .ContainSingle()
                .Which.Should()
                .NotContainAny(["\n", "\r"], "a client-chosen name must not start a line of its own");
            handlerTask.IsCompleted.Should().BeFalse("a refused message does not end the connection");

            await testCts.CancelAsync();
            gate.SetResult();
            await handlerTask;
        }
        finally
        {
            childStore.Release();
            _ = gate.TrySetResult();
        }
    }

    private static List<string> ErrorFrames(FakeWebSocket socket, string code) =>
        [.. socket.SentFrames.Where(f => f.Contains($"\"code\":\"{code}\"", StringComparison.Ordinal))];

    /// <summary>An error frame's <c>clientMessageId</c>, or null when the frame has none.</summary>
    private static string? EchoedClientMessageId(string frame)
    {
        using var doc = JsonDocument.Parse(frame);
        return doc.RootElement.TryGetProperty("clientMessageId", out var id) ? id.GetString() : null;
    }

    [Fact]
    public async Task PumpSubAgentStream_OnNonCancellationSourceFault_SendsStructuredError_AndClosesAbnormally()
    {
        // Finding #6: a NON-cancellation fault from the sub-agent message source (or serialization)
        // must surface a content-free structured `subagent_stream_failed` frame and close with an
        // ABNORMAL status, so the client can tell a hard failure apart from a clean backpressure close.
        const string secret = "SENTINEL-STREAM-FAULT-7c19-do-not-leak";
        const string agentId = "alpha";

        var socket = new FakeWebSocket();
        var connection = new WebSocketConnectionRegistry().Register($"subagent-{agentId}", socket);
        var manager = CreateManager(EmptyPool());
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await manager.PumpSubAgentStreamAsync(connection, OneMessageThenThrow(secret), agentId, testCts.Token);

        socket
            .SentContains("\"code\":\"subagent_stream_failed\"")
            .Should()
            .BeTrue("a hard sub-agent stream failure must surface a structured error frame");

        var frame = socket.SentFrames.First(f =>
            f.Contains("\"code\":\"subagent_stream_failed\"", StringComparison.Ordinal)
        );
        frame.Should().Contain("\"$type\":\"error\"");
        frame.Should().Contain(agentId);
        frame.Should().NotContain(secret, "the error frame must be content-free (no exception detail)");

        socket
            .LastCloseStatus.Should()
            .Be(
                WebSocketCloseStatus.InternalServerError,
                "a hard failure must close abnormally, not with NormalClosure"
            );
        socket.LastCloseStatus.Should().NotBe(WebSocketCloseStatus.NormalClosure);
    }

    [Fact]
    public async Task PumpSubAgentStream_OnCancellation_ClosesCleanly_WithoutErrorFrame()
    {
        // Finding #6: caller cancellation is the NORMAL teardown path — it must NOT be treated as a
        // stream failure. No `subagent_stream_failed` frame and no abnormal close from the pump wrapper
        // (the route performs the clean NormalClosure).
        const string agentId = "alpha";

        var socket = new FakeWebSocket();
        var connection = new WebSocketConnectionRegistry().Register($"subagent-{agentId}", socket);
        var manager = CreateManager(EmptyPool());
        using var cts = new CancellationTokenSource();

        var pumpTask = manager.PumpSubAgentStreamAsync(connection, BlockUntilCancelled(cts.Token), agentId, cts.Token);

        await cts.CancelAsync();
        await pumpTask;

        socket
            .SentContains("subagent_stream_failed")
            .Should()
            .BeFalse("cancellation is normal teardown, not a stream failure");
        socket.CloseAsyncCalled.Should().BeFalse("the pump wrapper must not close on cancellation");
        socket.LastCloseStatus.Should().NotBe(WebSocketCloseStatus.InternalServerError);
    }

    // ----- Task 3: stream_recovery resync control (shared by BOTH the primary /ws pump,
    // StreamMessagesToClientAsync, and this sub-agent focus pump, PumpSubAgentStreamAsync - both
    // route through the same private PumpMessagesToClientAsync with no per-caller branching, so
    // exercising it here proves parity for both) -----

    [Fact]
    public async Task PumpSubAgentStream_OnStreamRecoveryMessage_SendsContentFreeFrame_ClosesResyncRequired_NeverEmitsDone()
    {
        // A StreamRecoveryMessage is the terminal control MultiTurnAgentBase.PublishToSubscriber yields
        // when a slow subscriber's bounded channel is dropped (see MultiTurnAgentBase.SubscribeAsync). It
        // is NOT a run completion, so the shared pump must forward it as a content-free frame, close the
        // socket with the dedicated "resync_required" reason, and never emit the {"$type":"done"}
        // sentinel that an ordinary RunCompletedMessage would trigger.
        const string agentId = "alpha";
        const string secretPromptText = "SENTINEL-PROMPT-b3f1-must-not-reach-recovery-frame";

        var socket = new FakeWebSocket();
        var connection = new WebSocketConnectionRegistry().Register($"subagent-{agentId}", socket);
        var manager = CreateManager(EmptyPool());
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await manager.PumpSubAgentStreamAsync(
            connection,
            TextThenRecovery(
                secretPromptText,
                new StreamRecoveryMessage("thread-1", "run-1", "gen-1", StreamRecoveryReason.SlowConsumer)
            ),
            agentId,
            testCts.Token
        );

        // Exactly the preceding content frame plus the recovery frame - no done sentinel.
        socket.SentFrames.Should().HaveCount(2, "the ordinary delta plus the recovery frame, and nothing else");
        socket
            .SentContains("\"$type\":\"done\"")
            .Should()
            .BeFalse("a dropped subscriber must never see the done sentinel");

        var recoveryFrame = socket.SentFrames[1];
        recoveryFrame.Should().NotContain(secretPromptText, "the recovery control must carry no conversation content");

        using var doc = JsonDocument.Parse(recoveryFrame);
        doc.RootElement.GetProperty("$type").GetString().Should().Be("stream_recovery");
        doc.RootElement.GetProperty("reason").GetString().Should().Be("slow_consumer");
        doc.RootElement.GetProperty("threadId").GetString().Should().Be("thread-1");
        doc.RootElement.GetProperty("runId").GetString().Should().Be("run-1");
        doc.RootElement.GetProperty("generationId").GetString().Should().Be("gen-1");

        // Exact wire contract: content-free means ONLY these five properties - not merely "these are
        // present", but nothing else (e.g. IMessage.role/fromAgent/metadata) leaks alongside them.
        doc.RootElement.EnumerateObject()
            .Select(p => p.Name)
            .Should()
            .BeEquivalentTo(
                ["$type", "reason", "threadId", "runId", "generationId"],
                "a dropped subscriber's recovery control must carry identifiers and reason only"
            );

        socket.LastCloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
        socket.LastCloseStatusDescription.Should().Be("resync_required");
        socket.CloseAsyncCalled.Should().BeTrue("the connection must close deliberately after the recovery frame");
    }

    [Fact]
    public async Task PumpSubAgentStream_OnStreamRecoveryMessage_StopsPumping_AnyLaterSourceMessagesAreNeverSent()
    {
        // The recovery control is terminal: even if the wrapped source enumerates further messages after
        // it (defensive - MultiTurnAgentBase.SubscribeAsync never does this, but the pump itself must not
        // rely on that), PumpMessagesToClientAsync must break immediately and send nothing more.
        const string agentId = "beta";
        const string laterSecret = "SENTINEL-LATER-9c02-must-never-be-sent-after-recovery";

        var socket = new FakeWebSocket();
        var connection = new WebSocketConnectionRegistry().Register($"subagent-{agentId}", socket);
        var manager = CreateManager(EmptyPool());
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await manager.PumpSubAgentStreamAsync(
            connection,
            RecoveryThenMoreMessages(laterSecret),
            agentId,
            testCts.Token
        );

        socket.SentFrames.Should().ContainSingle("the recovery frame is terminal; nothing after it is ever pumped");
        socket
            .SentContains(laterSecret)
            .Should()
            .BeFalse("a message enumerated after the recovery control must never reach the client");
        socket.CloseAsyncCalled.Should().BeTrue();
        socket.LastCloseStatusDescription.Should().Be("resync_required");
    }

    [Fact]
    public async Task PumpSubAgentStream_OnStreamRecoveryMessage_ClosesResyncRequired_EvenWhenConnectionTokenCancelledRightAfterTheSend()
    {
        // Finding #2: a cancellation landing between the recovery frame's send and its deliberate close
        // must not be able to suppress that close (and the "resync_required" reason it carries) - the
        // close must use its own uncancellable token, the same way SendSubAgentStreamFailedErrorAsync
        // already does for its terminal close. FakeWebSocket.CloseAsync throws OperationCanceledException
        // for an already-cancelled token (as a real socket would); PumpMessagesToClientAsync swallows that
        // exception internally as normal teardown, so - if the close call used the connection's (now
        // cancelled) token - the close would silently never happen: CloseAsyncCalled would stay false and
        // "resync_required" would never reach the client.
        const string agentId = "gamma";
        var socket = new FakeWebSocket();
        var connection = new WebSocketConnectionRegistry().Register($"subagent-{agentId}", socket);
        var manager = CreateManager(EmptyPool());
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Simulate the race: cancel the connection token the instant the recovery frame's send completes,
        // before the pump's own close call runs.
        socket.OnSend = text =>
        {
            if (text.Contains("stream_recovery", StringComparison.Ordinal))
            {
                testCts.Cancel();
            }
        };

        await manager.PumpSubAgentStreamAsync(
            connection,
            RecoveryThenMoreMessages("irrelevant"),
            agentId,
            testCts.Token
        );

        socket
            .CloseAsyncCalled.Should()
            .BeTrue(
                "a cancellation racing right after the recovery frame's send must not suppress the deliberate close"
            );
        socket.LastCloseStatusDescription.Should().Be("resync_required");
    }

    [Fact]
    public async Task PumpSubAgentStream_OnReplayTruncatedRecovery_ForwardsFrame_KeepsPumping_NeverCloses()
    {
        // The truncated-replay advisory is NON-terminal (see StreamRecoveryReason.ReplayTruncated): only
        // the run's already-published PREFIX is missing, and the same subscription goes on to carry the
        // live tail. Closing here would force every consumer to reconnect, land on the same still-
        // truncated buffer, and be advised again for the rest of the run - a reconnect storm. So the pump
        // must forward the frame and KEEP GOING; only the slow-consumer drop (which really is terminal)
        // gets the "resync_required" close.
        const string agentId = "delta";
        const string liveTailText = "SENTINEL-LIVE-TAIL-71ab-must-reach-the-client";

        var socket = new FakeWebSocket();
        var connection = new WebSocketConnectionRegistry().Register($"subagent-{agentId}", socket);
        var manager = CreateManager(EmptyPool());
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await manager.PumpSubAgentStreamAsync(
            connection,
            TruncationAdvisoryThenLiveTail(liveTailText),
            agentId,
            testCts.Token
        );

        socket.SentFrames.Should().HaveCount(2, "the advisory frame plus the live tail that follows it");

        using var doc = JsonDocument.Parse(socket.SentFrames[0]);
        doc.RootElement.GetProperty("$type").GetString().Should().Be("stream_recovery");
        doc.RootElement.GetProperty("reason").GetString().Should().Be("replay_truncated");

        socket
            .SentContains(liveTailText)
            .Should()
            .BeTrue("the live tail after a truncated-replay advisory must still reach the client");
        socket
            .CloseAsyncCalled.Should()
            .BeFalse("a non-terminal advisory must not tear the socket down - that is what causes the reconnect storm");
        socket.LastCloseStatusDescription.Should().NotBe("resync_required");
    }

    [Fact]
    public void LogSubAgentRelayFailure_NeverLeaksExceptionText_WhenExceptionMessageCarriesSecret()
    {
        // Finding #793 (EUII): the relay-failure log must record only a stable category + content-free
        // identifiers, never the exception (its Message/ToString can echo prompt/transcript/tool
        // content). The capturing logger now inspects BOTH the formatted state AND exception text.
        const string sentinel = "SENTINEL-SECRET-relay-transcript-4d2a";
        var capture = new CapturingLogger<ChatWebSocketManager>();
        var manager = CreateManager(EmptyPool(), capture);

        // The exception message carries the secret (as a downstream provider/store fault would); the
        // type name is content-free.
        manager.LogSubAgentRelayFailure("alpha", byteCount: 42, new InvalidOperationException(sentinel));

        capture.Entries.Should().NotBeEmpty("the relay failure must still be logged (category only)");
        capture
            .Entries.Should()
            .Contain(e => e.Contains("relay_failed", StringComparison.Ordinal), "the stable category must be logged");
        capture
            .Entries.Should()
            .NotContain(
                e => e.Contains(sentinel, StringComparison.Ordinal),
                "no captured entry (state OR exception text) may contain the secret"
            );
    }

    // ----- helpers -----

    private static ChatWebSocketManager CreateManager(
        MultiTurnAgentPool pool,
        ILogger<ChatWebSocketManager>? logger = null,
        IConversationStore? store = null
    ) =>
        new(
            pool,
            new WebSocketConnectionRegistry(),
            new LmStreaming.Sample.Services.WorkflowRunRegistry(),
            new PendingAuthCoordinator(
                Mock.Of<IAuthEventNotifier>(),
                new AuthOptions(),
                NullLogger<PendingAuthCoordinator>.Instance
            ),
            store ?? new InMemoryConversationStore(),
            new LmStreaming.Sample.Tests.Services.NoOpSandboxEnvApplier(),
            logger ?? NullLogger<ChatWebSocketManager>.Instance
        );

    /// <summary>
    /// Captures every formatted log message AND the exception text (<c>exception?.ToString()</c>) so
    /// tests can assert on the ABSENCE of content across BOTH the message template state and any
    /// exception handed to the logger — a real logging provider serializes the exception, so a leak via
    /// the exception object (not the formatted state) must be caught too.
    /// </summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _entries = [];
        private readonly Lock _lock = new();

        public IReadOnlyList<string> Entries
        {
            get
            {
                lock (_lock)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var message = formatter(state, exception);
            lock (_lock)
            {
                _entries.Add(message);
                if (exception is not null)
                {
                    _entries.Add(exception.ToString());
                }
            }
        }
    }

    /// <summary>
    /// A store that has stopped saving: every message append waits until <see cref="Release"/> (or its caller
    /// gives up), so the rows an agent issues stay unsaved. Everything else goes straight to the inner store.
    /// </summary>
    private sealed class AppendHoldStore(IConversationStore inner) : IConversationStore
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes once the first append has arrived and is being held.</summary>
        public Task FirstHeld => _held.Task;

        /// <summary>Lets every held append through, and every later one without waiting.</summary>
        public void Release() => _release.TrySetResult();

        public async Task AppendMessagesAsync(
            string threadId,
            IReadOnlyList<PersistedMessage> messages,
            CancellationToken ct = default
        )
        {
            _ = _held.TrySetResult();
            await _release.Task.WaitAsync(ct);
            await inner.AppendMessagesAsync(threadId, messages, ct);
        }

        public Task<IReadOnlyList<PersistedMessage>> LoadMessagesAsync(
            string threadId,
            CancellationToken ct = default
        ) => inner.LoadMessagesAsync(threadId, ct);

        public Task ReplaceMessageAsync(
            string threadId,
            PersistedMessage replacement,
            CancellationToken ct = default
        ) => inner.ReplaceMessageAsync(threadId, replacement, ct);

        public Task SaveMetadataAsync(string threadId, ThreadMetadata metadata, CancellationToken ct = default) =>
            inner.SaveMetadataAsync(threadId, metadata, ct);

        public Task<ThreadMetadata?> LoadMetadataAsync(string threadId, CancellationToken ct = default) =>
            inner.LoadMetadataAsync(threadId, ct);

        public Task UpdateMetadataAsync(
            string threadId,
            Func<ThreadMetadata?, ThreadMetadata> update,
            CancellationToken ct = default
        ) => inner.UpdateMetadataAsync(threadId, update, ct);

        public Task DeleteThreadAsync(string threadId, CancellationToken ct = default) =>
            inner.DeleteThreadAsync(threadId, ct);

        public Task<IReadOnlyList<ThreadMetadata>> ListThreadsAsync(
            int limit = 50,
            int offset = 0,
            ConversationListOptions? options = null,
            CancellationToken ct = default
        ) => inner.ListThreadsAsync(limit, offset, options, ct);

        public Task<IReadOnlyList<ThreadMetadata>> ListThreadsAsync(
            ConversationListScope scope,
            int limit = 50,
            int offset = 0,
            ConversationListOptions? options = null,
            CancellationToken ct = default
        ) => inner.ListThreadsAsync(scope, limit, offset, options, ct);
    }

    private static MultiTurnAgentLoop CreateParentLoop(
        Func<IStreamingAgent> childFactory,
        int maxConcurrent = 5,
        Func<string, IConversationStore>? childStoreFactory = null
    )
    {
        var options = new SubAgentOptions
        {
            Templates = new Dictionary<string, SubAgentTemplate>
            {
                [TemplateName] = new SubAgentTemplate
                {
                    Name = TemplateName,
                    SystemPrompt = "You are a worker.",
                    AgentFactory = childFactory,
                    ConversationStoreFactory = childStoreFactory,
                },
            },
            MaxConcurrentSubAgents = maxConcurrent,
        };

        return new MultiTurnAgentLoop(
            new ScriptedSubAgentProvider((messages, ct) => EmptyStream()),
            new FunctionRegistry(),
            threadId: ParentThreadId,
            subAgentOptions: options
        );
    }

    /// <summary>
    /// A child provider factory whose first provider answers at once, and whose every later one (a rebuilt child's)
    /// streams <c>chunk-one</c> and <c>chunk-two</c>, then holds its run until <paramref name="gate"/> completes.
    /// </summary>
    private static Func<IStreamingAgent> FirstRunAnswersThenBlocks(Task gate)
    {
        var built = 0;
        return () =>
            Interlocked.Increment(ref built) == 1
                ? new ScriptedSubAgentProvider((messages, ct) => OneMessageThenComplete())
                : new ScriptedSubAgentProvider((messages, ct) => TwoMessagesThenBlock(gate, ct));
    }

    /// <summary>One wait in a store call: <c>Entered</c> completes when the call arrives, <c>Release</c> lets it go on.</summary>
    private sealed class StoreHold
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// A child store, shared by every instance of the child so a released child is rebuilt from what it saved, which
    /// can hold the next read of one thread's metadata. A rebuilt child's history recovery starts with the read of its
    /// own, after the restart has swapped the replacement in and before it starts the replacement's run and the
    /// monitor's subscription. Everything else goes straight to the inner store.
    /// </summary>
    private sealed class RecoveryHoldStore(IConversationStore inner) : IConversationStore
    {
        private readonly Lock _lock = new();
        private (string ThreadId, StoreHold Hold)? _hold;

        public StoreHold HoldNextMetadataLoad(string threadId)
        {
            var hold = new StoreHold();
            lock (_lock)
            {
                _hold = (threadId, hold);
            }

            return hold;
        }

        public async Task<ThreadMetadata?> LoadMetadataAsync(string threadId, CancellationToken ct = default)
        {
            StoreHold? hold = null;
            lock (_lock)
            {
                if (_hold is { } armed && string.Equals(armed.ThreadId, threadId, StringComparison.Ordinal))
                {
                    hold = armed.Hold;
                    _hold = null;
                }
            }

            if (hold is not null)
            {
                _ = hold.Entered.TrySetResult();
                await hold.Release.Task.WaitAsync(ct);
            }

            return await inner.LoadMetadataAsync(threadId, ct);
        }

        public Task AppendMessagesAsync(
            string threadId,
            IReadOnlyList<PersistedMessage> messages,
            CancellationToken ct = default
        ) => inner.AppendMessagesAsync(threadId, messages, ct);

        public Task<IReadOnlyList<PersistedMessage>> LoadMessagesAsync(
            string threadId,
            CancellationToken ct = default
        ) => inner.LoadMessagesAsync(threadId, ct);

        public Task ReplaceMessageAsync(
            string threadId,
            PersistedMessage replacement,
            CancellationToken ct = default
        ) => inner.ReplaceMessageAsync(threadId, replacement, ct);

        public Task SaveMetadataAsync(string threadId, ThreadMetadata metadata, CancellationToken ct = default) =>
            inner.SaveMetadataAsync(threadId, metadata, ct);

        public Task UpdateMetadataAsync(
            string threadId,
            Func<ThreadMetadata?, ThreadMetadata> update,
            CancellationToken ct = default
        ) => inner.UpdateMetadataAsync(threadId, update, ct);

        public Task DeleteThreadAsync(string threadId, CancellationToken ct = default) =>
            inner.DeleteThreadAsync(threadId, ct);

        public Task<IReadOnlyList<ThreadMetadata>> ListThreadsAsync(
            int limit = 50,
            int offset = 0,
            ConversationListOptions? options = null,
            CancellationToken ct = default
        ) => inner.ListThreadsAsync(limit, offset, options, ct);

        public Task<IReadOnlyList<ThreadMetadata>> ListThreadsAsync(
            ConversationListScope scope,
            int limit = 50,
            int offset = 0,
            ConversationListOptions? options = null,
            CancellationToken ct = default
        ) => inner.ListThreadsAsync(scope, limit, offset, options, ct);
    }

    /// <summary>The thread of the child <paramref name="agentId"/>, which every instance of it shares.</summary>
    private static string ChildThreadId(SubAgentManager manager, string agentId)
    {
        manager.TryGetAgent(agentId, out var child).Should().BeTrue();
        return child!.ThreadId;
    }

    /// <summary>
    /// Spawns <c>alpha</c>, lets its first run finish and settle, then releases its loop (#830): the child is left
    /// between instances, a stand-in until a message rebuilds it. Returns the child's id.
    /// </summary>
    private static async Task<string> SpawnSettledAndReleaseAsync(SubAgentManager manager, CancellationToken ct)
    {
        SubAgentState? finished = null;
        manager.AfterSettlingRunCompletionForTest = (state, _) =>
        {
            finished ??= state;
            return Task.CompletedTask;
        };
        var agentId = ParseAgentId(
            await manager.SpawnAsync(TemplateName, "do work", name: "alpha", runInBackground: true)
        );
        await Wait.UntilAsync(() => finished is { IsSettled: true }, "the child's first run has settled");
        manager.AfterSettlingRunCompletionForTest = null;

        (await manager.ReleaseFinishedAgentsAsync(DateTimeOffset.UtcNow, ct))
            .Should()
            .Be(1, "the finished child's loop is released");
        return agentId;
    }

    private static MultiTurnAgentPool CreatePoolReturning(IMultiTurnAgent agent) =>
        new((_, _, _) => new MultiTurnAgentPool.AgentCreationResult(agent), NullLogger<MultiTurnAgentPool>.Instance);

    /// <summary>A pool whose creation factory is never invoked — for tests exercising only the seam
    /// methods (pump/relay logging) that do not resolve an agent.</summary>
    private static MultiTurnAgentPool EmptyPool() =>
        new(
            (_, _, _) => throw new InvalidOperationException("agent creation is unused in this test"),
            NullLogger<MultiTurnAgentPool>.Instance
        );

    private static void RegisterParent(MultiTurnAgentPool pool) =>
        _ = pool.GetOrCreateAgent(ParentThreadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);

    private static string ParseAgentId(string spawnJson)
    {
        using var doc = JsonDocument.Parse(spawnJson);
        return doc.RootElement.GetProperty("agent_id").GetString()!;
    }

    private static async IAsyncEnumerable<IMessage> TwoMessagesThenBlock(
        Task gate,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        yield return new TextMessage { Role = Role.Assistant, Text = "chunk-one" };
        yield return new TextMessage { Role = Role.Assistant, Text = "chunk-two" };
        await gate.WaitAsync(ct);
    }

    private static async IAsyncEnumerable<IMessage> EchoLastUserText(IEnumerable<IMessage> messages)
    {
        var last = messages.OfType<TextMessage>().Last(m => m.Role == Role.User).Text;
        await Task.CompletedTask;
        yield return new TextMessage { Role = Role.Assistant, Text = $"echo: {last}" };
    }

    private static async IAsyncEnumerable<IMessage> EmptyStream()
    {
        await Task.CompletedTask;
        yield break;
    }

    private static async IAsyncEnumerable<IMessage> OneMessageThenComplete()
    {
        await Task.CompletedTask;
        yield return new TextMessage { Role = Role.Assistant, Text = "ack" };
    }

    /// <summary>Yields one frame, then faults with a NON-cancellation exception whose message carries a
    /// secret — models a source-enumeration/serialization fault that must NOT reach the client frame.</summary>
    private static async IAsyncEnumerable<IMessage> OneMessageThenThrow(string secret)
    {
        await Task.CompletedTask;
        yield return new TextMessage { Role = Role.Assistant, Text = "chunk-one" };
        throw new InvalidOperationException(secret);
    }

    /// <summary>Yields one ordinary content frame, then the terminal recovery control (Task 3) - models a
    /// dropped subscriber whose already-buffered backlog is delivered before the resync signal.</summary>
    private static async IAsyncEnumerable<IMessage> TextThenRecovery(
        string precedingText,
        StreamRecoveryMessage recovery
    )
    {
        await Task.CompletedTask;
        yield return new TextMessage { Role = Role.Assistant, Text = precedingText };
        yield return recovery;
    }

    /// <summary>Yields the terminal recovery control first, then a further message - proves the pump
    /// stops at the recovery control regardless of what the source does afterward.</summary>
    private static async IAsyncEnumerable<IMessage> RecoveryThenMoreMessages(string laterText)
    {
        await Task.CompletedTask;
        yield return new StreamRecoveryMessage("thread-2", "run-2", "gen-2", StreamRecoveryReason.SlowConsumer);
        yield return new TextMessage { Role = Role.Assistant, Text = laterText };
    }

    /// <summary>Yields the NON-terminal truncated-replay advisory first, then the run's live tail -
    /// exactly the shape <c>MultiTurnAgentBase.SubscribeAsync</c> produces for a subscription that joins
    /// a run whose replay buffer has been capped.</summary>
    private static async IAsyncEnumerable<IMessage> TruncationAdvisoryThenLiveTail(string laterText)
    {
        await Task.CompletedTask;
        yield return new StreamRecoveryMessage("thread-3", "run-3", "gen-3", StreamRecoveryReason.ReplayTruncated);
        yield return new TextMessage { Role = Role.Assistant, Text = laterText };
    }

    /// <summary>Blocks until the enumeration is cancelled (the normal-teardown path).</summary>
    private static async IAsyncEnumerable<IMessage> BlockUntilCancelled([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    /// <summary>
    /// A provider whose stream is scripted per invocation. Only <c>GenerateReplyStreamingAsync</c> is
    /// exercised by <see cref="MultiTurnAgentLoop"/>.
    /// </summary>
    private sealed class ScriptedSubAgentProvider : IStreamingAgent
    {
        private readonly Func<IEnumerable<IMessage>, CancellationToken, IAsyncEnumerable<IMessage>> _script;

        public ScriptedSubAgentProvider(
            Func<IEnumerable<IMessage>, CancellationToken, IAsyncEnumerable<IMessage>> script
        ) => _script = script;

        public Task<IEnumerable<IMessage>> GenerateReplyAsync(
            IEnumerable<IMessage> messages,
            GenerateReplyOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<IEnumerable<IMessage>>([]);

        public Task<IAsyncEnumerable<IMessage>> GenerateReplyStreamingAsync(
            IEnumerable<IMessage> messages,
            GenerateReplyOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(_script(messages, cancellationToken));
    }

    /// <summary>
    /// A provider that records every distinct user prompt it is invoked with. Its first run (whose
    /// last user text equals <c>blockOnPromptText</c>) blocks on a gate so the child stays
    /// long-running; every later run completes immediately so injected/relayed prompts drain.
    /// </summary>
    private sealed class RecordingSubAgentProvider : IStreamingAgent
    {
        private readonly Task _blockGate;
        private readonly string _blockOnPromptText;
        private readonly HashSet<string> _received = [];
        private readonly Lock _lock = new();
        private readonly SemaphoreSlim _activity = new(0);

        public RecordingSubAgentProvider(Task blockGate, string blockOnPromptText)
        {
            _blockGate = blockGate;
            _blockOnPromptText = blockOnPromptText;
        }

        public IReadOnlyList<string> ReceivedPrompts
        {
            get
            {
                lock (_lock)
                {
                    return [.. _received];
                }
            }
        }

        public bool ReceivedContains(string text)
        {
            lock (_lock)
            {
                return _received.Contains(text);
            }
        }

        public async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            while (!condition())
            {
                await _activity.WaitAsync(cts.Token);
            }
        }

        public Task<IEnumerable<IMessage>> GenerateReplyAsync(
            IEnumerable<IMessage> messages,
            GenerateReplyOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<IEnumerable<IMessage>>([]);

        public Task<IAsyncEnumerable<IMessage>> GenerateReplyStreamingAsync(
            IEnumerable<IMessage> messages,
            GenerateReplyOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            var userTexts = messages
                .OfType<TextMessage>()
                .Where(m => m.Role == Role.User && !string.IsNullOrEmpty(m.Text))
                .Select(m => m.Text)
                .ToList();

            lock (_lock)
            {
                foreach (var t in userTexts)
                {
                    _ = _received.Add(t);
                }
            }
            _ = _activity.Release();

            var shouldBlock = userTexts.Count > 0 && userTexts[^1] == _blockOnPromptText;
            return Task.FromResult(Stream(shouldBlock, cancellationToken));
        }

        private async IAsyncEnumerable<IMessage> Stream(bool shouldBlock, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new TextMessage { Role = Role.Assistant, Text = "ack" };
            if (shouldBlock)
            {
                await _blockGate.WaitAsync(ct);
            }
        }
    }

    /// <summary>
    /// A minimal in-memory <see cref="System.Net.WebSockets.WebSocket"/> test double: captures every
    /// outbound text frame, feeds inbound frames from an in-memory queue, and tracks how many frames
    /// the receive loop has dequeued (to prove non-blocking relaying).
    /// </summary>
    private sealed class FakeWebSocket : System.Net.WebSockets.WebSocket
    {
        private readonly Channel<InboundFrame> _inbound = Channel.CreateUnbounded<InboundFrame>(
            new UnboundedChannelOptions { SingleReader = true }
        );

        private readonly List<string> _sent = [];
        private readonly Lock _lock = new();
        private readonly SemaphoreSlim _activity = new(0);
        private WebSocketState _state = WebSocketState.Open;
        private int _receivedFrameCount;
        private InboundFrame? _current;
        private int _currentOffset;

        private readonly record struct InboundFrame(byte[] Payload, WebSocketMessageType Type, bool EndOfMessage);

        public bool CloseAsyncCalled { get; private set; }

        public WebSocketCloseStatus? LastCloseStatus { get; private set; }

        /// <summary>Captures the close description passed to CloseAsync (Task 3: proves a
        /// stream_recovery close uses the dedicated "resync_required" reason, not an ad-hoc string).</summary>
        public string? LastCloseStatusDescription { get; private set; }

        public int ReceivedFrameCount => Volatile.Read(ref _receivedFrameCount);

        public IReadOnlyList<string> SentFrames
        {
            get
            {
                lock (_lock)
                {
                    return [.. _sent];
                }
            }
        }

        /// <summary>
        /// Test seam (Task 3, Finding #2): invoked synchronously with each sent frame's text, after it is
        /// recorded, letting a test simulate a real socket's send completing right before the caller's
        /// cancellation token is cancelled - e.g. to prove a subsequent close call must use its own,
        /// uncancellable token rather than the connection's, or the close (and its "resync_required"
        /// reason) can be silently lost to <see cref="OperationCanceledException"/>.
        /// </summary>
        public Action<string>? OnSend { get; set; }

        public bool SentContains(string fragment)
        {
            lock (_lock)
            {
                return _sent.Any(f => f.Contains(fragment, StringComparison.Ordinal));
            }
        }

        public void EnqueueTextFrame(string text) =>
            _inbound.Writer.TryWrite(
                new InboundFrame(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, EndOfMessage: true)
            );

        /// <summary>Enqueues a text fragment; set <paramref name="endOfMessage"/> false to split a message.</summary>
        public void EnqueueTextFragment(byte[] payload, bool endOfMessage) =>
            _inbound.Writer.TryWrite(new InboundFrame(payload, WebSocketMessageType.Text, endOfMessage));

        /// <summary>Enqueues a single binary frame (rejected by the text-only receive pump).</summary>
        public void EnqueueBinaryFrame(byte[] payload) =>
            _inbound.Writer.TryWrite(new InboundFrame(payload, WebSocketMessageType.Binary, EndOfMessage: true));

        public async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
        {
            while (!condition())
            {
                await _activity.WaitAsync(ct);
            }
        }

        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken
        )
        {
            var text = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
            lock (_lock)
            {
                _sent.Add(text);
            }
            _ = _activity.Release();
            OnSend?.Invoke(text);
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken
        )
        {
            if (_current is null)
            {
                _current = await _inbound.Reader.ReadAsync(cancellationToken);
                _currentOffset = 0;
            }

            _ = Interlocked.Increment(ref _receivedFrameCount);
            _ = _activity.Release();

            var frame = _current.Value;

            if (frame.Type == WebSocketMessageType.Close)
            {
                _current = null;
                _state = WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true);
            }

            var remaining = frame.Payload.Length - _currentOffset;
            var count = Math.Min(remaining, buffer.Count);
            Array.Copy(frame.Payload, _currentOffset, buffer.Array!, buffer.Offset, count);
            _currentOffset += count;

            bool endOfMessage;
            if (_currentOffset >= frame.Payload.Length)
            {
                // This frame is fully delivered: honor its own end-of-message marker (false when the
                // caller split a single logical message into multiple fragments).
                endOfMessage = frame.EndOfMessage;
                _current = null;
            }
            else
            {
                // The frame was larger than the receive buffer, so more chunks of it remain.
                endOfMessage = false;
            }

            return new WebSocketReceiveResult(count, frame.Type, endOfMessage);
        }

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken
        )
        {
            // A real WebSocket implementation throws OperationCanceledException for an
            // already-cancelled token (Task 3, Finding #2's close-seam test relies on this).
            cancellationToken.ThrowIfCancellationRequested();
            CloseAsyncCalled = true;
            LastCloseStatus = closeStatus;
            LastCloseStatusDescription = statusDescription;
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken
        )
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override void Abort() => _state = WebSocketState.Aborted;

        public override void Dispose() { }
    }
}
