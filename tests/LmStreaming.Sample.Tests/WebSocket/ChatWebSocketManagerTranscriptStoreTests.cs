using AchieveAi.LmDotnetTools.LmTestUtils;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.Tests.TestDoubles;
using LmStreaming.Sample.WebSocket;
using Microsoft.Extensions.Logging;

namespace LmStreaming.Sample.Tests.WebSocket;

/// <summary>
/// What an open <c>/ws</c> connection does with a message its agent refuses because the conversation store is
/// not saving the transcript (#1038).
/// </summary>
public sealed class ChatWebSocketManagerTranscriptStoreTests
{
    [Fact]
    public async Task ARefusedMessage_GetsAnErrorFrameWithItsCode_AndTheSocketStaysOpenForTheNextOne()
    {
        // Unhandled, the refusal escaped the receive pump and the socket was aborted with no frame. Unlike a
        // handoff it is not cured by reconnecting, and the run already in progress still streams on this
        // socket, so it is answered without a close.
        const string ThreadId = "store-behind-socket";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var pool = new MultiTurnAgentPool(
            (threadId, _, _) =>
                new MultiTurnAgentPool.AgentCreationResult(
                    new BackloggedAgent(threadId) { KeepSubscriptionOpen = true }
                ),
            NullLogger<MultiTurnAgentPool>.Instance
        );

        var socket = new FakeWebSocket();
        var handlerTask = CreateManager(pool)
            .HandleConnectionAsync(
                socket,
                ThreadId,
                mode: null,
                providerId: null,
                requestResponseDumpFileName: null,
                recordWriter: null,
                cancellationToken: cts.Token,
                workspaceId: null,
                ownerUserId: "alice"
            );
        await Wait.UntilAsync(
            () => pool.HasAgent(ThreadId),
            "the connection pooled its agent",
            cancellationToken: cts.Token
        );
        var agent = (BackloggedAgent)pool.GetOrCreateAgent(ThreadId, DefaultMode());

        socket.EnqueueTextFrame( /*lang=json,strict*/
            """{"Message":"are you there?","ClientMessageId":"m-1"}"""
        );

        // The trailing quote is load-bearing: a bare prefix would also match a longer code.
        await socket.WaitUntilAsync(() => socket.SentContains("\"code\":\"transcript_store_unresponsive\""), cts.Token);
        var frame = socket.SentFrames.Single(f =>
            f.Contains("transcript_store_unresponsive", StringComparison.Ordinal)
        );
        frame.Should().Contain("\"$type\":\"error\"").And.Contain("\"clientMessageId\":\"m-1\"");
        frame.Should().NotContain("are you there?", "the frame carries no message body");
        socket.CloseAsyncCalled.Should().BeFalse("a refused message does not end the connection");
        agent.SendCount.Should().Be(0);

        agent.Backlogged = false;
        socket.EnqueueTextFrame( /*lang=json,strict*/
            """{"Message":"and now?"}"""
        );
        // Polled: an accepted message sends no frame, so a wait on socket activity would never wake.
        await Wait.UntilAsync(
            () => agent.SendCount == 1,
            "the next message reached the agent",
            cancellationToken: cts.Token
        );

        await cts.CancelAsync();
        await handlerTask;
    }

    [Fact]
    public async Task The_refusal_warning_keeps_a_thread_id_with_a_line_break_on_one_log_line()
    {
        // The thread id is the client's own query value and the console log renders it verbatim, so a line break
        // in it would start a line that looks like one of the host's own.
        const string ThreadId = "forged\r\n[00:00:00 ERR] not the host";
        var logger = new CapturingLogger<ChatWebSocketManager>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var pool = new MultiTurnAgentPool(
            (threadId, _, _) =>
                new MultiTurnAgentPool.AgentCreationResult(
                    new BackloggedAgent(threadId) { KeepSubscriptionOpen = true }
                ),
            NullLogger<MultiTurnAgentPool>.Instance
        );

        var socket = new FakeWebSocket();
        var handlerTask = CreateManager(pool, logger)
            .HandleConnectionAsync(
                socket,
                ThreadId,
                mode: null,
                providerId: null,
                requestResponseDumpFileName: null,
                recordWriter: null,
                cancellationToken: cts.Token,
                workspaceId: null,
                ownerUserId: "alice"
            );
        await Wait.UntilAsync(
            () => pool.HasAgent(ThreadId),
            "the connection pooled its agent",
            cancellationToken: cts.Token
        );
        socket.EnqueueTextFrame( /*lang=json,strict*/
            """{"Message":"are you there?","ClientMessageId":"m-1"}"""
        );
        await socket.WaitUntilAsync(() => socket.SentContains("\"code\":\"transcript_store_unresponsive\""), cts.Token);

        var warning = logger
            .Entries.Should()
            .ContainSingle(e =>
                e.Level == LogLevel.Warning && e.Message.Contains(" refused: ", StringComparison.Ordinal)
            )
            .Subject.Message;
        warning.Should().NotContainAny(["\r", "\n"], "one refusal is one log line").And.Contain("forged");

        await cts.CancelAsync();
        await handlerTask;
    }

    private static AgentProfile DefaultMode() => SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;

    private static ChatWebSocketManager CreateManager(
        MultiTurnAgentPool pool,
        ILogger<ChatWebSocketManager>? logger = null
    ) =>
        new(
            pool,
            new WebSocketConnectionRegistry(),
            new WorkflowRunRegistry(),
            new PendingAuthCoordinator(
                Mock.Of<IAuthEventNotifier>(),
                new AuthOptions(),
                NullLogger<PendingAuthCoordinator>.Instance
            ),
            new InMemoryConversationStore(),
            new LmStreaming.Sample.Tests.Services.NoOpSandboxEnvApplier(),
            logger ?? NullLogger<ChatWebSocketManager>.Instance
        );
}
