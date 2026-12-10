using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.Collaboration;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;
using AchieveAi.LmDotnetTools.LmTestUtils;
using AchieveAi.LmDotnetTools.LmTestUtils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace LmMultiTurn.Tests.Persistence;

/// <summary>
/// Rows are saved one at a time, in order, and none is dropped, so a store that stops answering keeps every
/// later row queued in memory. Refusing new input is what bounds that queue (#1038). These pin the in-order
/// chain the base saves on; the compaction saver's queue is pinned in <c>CompactionLoopTests</c>.
/// </summary>
public class UnsavedRowLimitTests
{
    private const string ThreadId = "unsaved-row-limit-thread";
    private const string RunId = "run-1";
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task At_the_limit_new_input_is_refused_before_anything_is_recorded_until_every_waiting_row_is_saved()
    {
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: _ => true);
        var logger = new CapturingLogger<RowProbe>();
        var observer = new RecordingObserver();
        await using var agent = new RowProbe(store, new CaughtUpLogger(logger))
        {
            MaxUnsavedRows = 2,
            InputAcceptanceObserver = observer,
        };
        try
        {
            agent.Issue("first");
            agent.Issue("second");
            await store.FirstHeld.WaitAsync(Watchdog);

            var send = () => agent.SendAsync([Text("refused")]).AsTask();
            var refused = (await send.Should().ThrowAsync<TranscriptStoreUnresponsiveException>()).Which;
            refused.ThreadId.Should().Be(ThreadId);
            refused.UnsavedRows.Should().Be(2);
            refused.Limit.Should().Be(2);

            var trySend = () => agent.TrySendAsync([Text("refused too")], inputId: "input-refused").AsTask();
            await trySend.Should().ThrowAsync<TranscriptStoreUnresponsiveException>();

            observer.AcceptedSnapshot().Should().BeEmpty("a refused input is never announced");
            (await store.ListAcceptedInputIdsAsync(ThreadId)).Should().BeEmpty("nor recorded as accepted");
            agent.QueuedInputCount.Should().Be(0, "nor queued");
            logger
                .CountAtLevel(LogLevel.Error, "refuses new input")
                .Should()
                .Be(1, "an episode is reported once, however many sends it refuses");

            // An episode lasts until every waiting row is saved, not just while the count is at the limit.
            agent.MaxUnsavedRows = 10;
            await send.Should().ThrowAsync<TranscriptStoreUnresponsiveException>();

            store.Release();
            await agent.CaughtUp.WaitAsync(Watchdog);

            var receipt = await agent.SendAsync([Text("accepted")]);
            observer.AcceptedSnapshot().Should().ContainSingle().Which.InputId.Should().Be(receipt.ReceiptId);
            logger.CountAtLevel(LogLevel.Information, "accepts input again").Should().Be(1);
            logger.CountAtLevel(LogLevel.Error, "refuses new input").Should().Be(1);
            (await SaveWait.StoredTextsAsync(store, ThreadId))
                .Should()
                .Equal(["first", "second"], "no row is dropped or reordered while input is refused");
        }
        finally
        {
            store.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deferred_placeholder_waits_its_turn_behind_a_held_row_and_one_withdrawn_meanwhile_keeps_the_order(
        bool withdrawn
    )
    {
        // A placeholder used to be written directly, so it reached the store while a row issued before it was
        // still held there, and the store then held a tool's placeholder ahead of the call that made it (#1038).
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: IsHeld);
        await using var agent = new RowProbe(store, new CaughtUpLogger(new CapturingLogger<RowProbe>()));
        try
        {
            agent.Issue("held");
            await store.FirstHeld.WaitAsync(Watchdog);

            using var withdraw = new CancellationTokenSource();
            var placeholder = agent.AppendPlaceholderAsync("placeholder", withdraw.Token);
            if (withdrawn)
            {
                await withdraw.CancelAsync();
                await placeholder
                    .Awaiting(p => p)
                    .Should()
                    .ThrowAsync<OperationCanceledException>("a placeholder still waiting its turn is withdrawn");
            }

            agent.Issue("after");

            // Each call runs on the caller's thread as far as its first wait, so a row free to go would already
            // have reached the store.
            Texts(store.Arrivals)
                .Should()
                .Equal(["held"], "nothing may reach the store while a row issued before it is held there");
            placeholder.IsCompleted.Should().Be(withdrawn);

            store.Release();
            if (!withdrawn)
            {
                await placeholder.WaitAsync(Watchdog);
            }

            (await SaveWait.StoredTextsEventuallyAsync(store, ThreadId, withdrawn ? 2 : 3))
                .Should()
                .Equal(withdrawn ? ["held", "after"] : ["held", "placeholder", "after"]);
        }
        finally
        {
            store.Release();
        }
    }

    [Fact]
    public async Task A_sub_agents_completion_reaches_a_parent_that_refuses_new_input_and_is_saved_in_order()
    {
        // The parent refuses new input while its store is behind, and a child's completion arrives through the
        // same send. Refused, the child's result was lost for good with an Error log: nothing retries it.
        const string ParentThread = "parent-refusing-input-thread";
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: _ => true);
        var parentReplies = new Queue<string>(["answer", "noted"]);
        await using var parent = new MultiTurnAgentLoop(
            Model(() => parentReplies.Dequeue()),
            new FunctionRegistry(),
            ParentThread,
            store: store,
            logger: new CapturingLogger<MultiTurnAgentLoop>()
        )
        {
            MaxUnsavedRows = 1,
        };
        var clock = new SaveWaitTestClock();
        parent.SaveWaitClock = clock;
        parent.IssuedSavesWaitBudget = Budget;
        var completions = 0;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new RunCompletionProbe<bool>(
            parent,
            completed =>
            {
                if (Interlocked.Increment(ref completions) == 2)
                {
                    _ = answered.TrySetResult();
                }

                return Task.FromResult(true);
            }
        );
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = parent.RunAsync(cts.Token);
        var templates = new Dictionary<string, SubAgentTemplate>
        {
            ["helper"] = new() { SystemPrompt = "You help.", AgentFactory = () => Model(() => "child done") },
        };
        var manager = new SubAgentManager(
            parent,
            [],
            new Dictionary<string, ToolHandler>(),
            new SubAgentOptions { Templates = templates },
            new MutableSubAgentTemplateSource(templates)
        );
        try
        {
            var run = SaveWait.RunAsync(parent, "hi", cts.Token);
            await clock.RunOutAsync(Budget, probe, publishedBefore: 0, cts.Token);
            (await run.WaitAsync(Watchdog, cts.Token)).IsError.Should().BeFalse();
            var send = () => parent.SendAsync([Text("refused")]).AsTask();
            await send.Should().ThrowAsync<TranscriptStoreUnresponsiveException>("the store has saved nothing yet");

            _ = await manager.SpawnAsync("helper", "Look it up", runInBackground: true, ct: cts.Token);

            // Taken and answered while every row is still held: the parent ran a turn on the notice.
            await answered.Task.WaitAsync(Watchdog, cts.Token);
            Texts(store.Arrivals).Should().Equal(["hi"], "the store still holds the first row");

            store.Release();
            (await StoredRowsEventuallyAsync(store, ParentThread, 4, cts.Token))
                .Should()
                .Equal(
                    ["hi", "answer", NotifyKinds.SubAgentCompletion, "noted"],
                    "the notice and its answer are saved after the rows held ahead of them"
                );
        }
        finally
        {
            store.Release();
            await Wait.ForTeardownAsync(manager, "the sub-agent manager under test");
            await cts.CancelAsync();
        }
    }

    [Theory]
    [InlineData(NotifyKinds.SubAgentCompletion, true)]
    [InlineData(NotifyKinds.DescendantQuestion, true)]
    [InlineData(NotifyKinds.WorkflowCompletion, true)]
    [InlineData(NotifyKinds.BackgroundTask, true)]
    [InlineData(NotifyKinds.ContextDiscovery, false)]
    [InlineData(NotifyKinds.ClientNotification, false)]
    [InlineData(NotifyKinds.TodoNudge, false)]
    [InlineData(NotifyKinds.TodoDigest, false)]
    [InlineData(UserText, false)]
    [InlineData(PeerMessage, false)]
    [InlineData(ReportWithNewInput, false)]
    public async Task While_input_is_refused_both_sends_take_only_a_report_on_work_already_accepted(
        string source,
        bool taken
    )
    {
        // A report on work the agent took on is taken while it refuses new input, so its result is not lost;
        // anything else is new input and refused like a user's (#1038).
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: _ => true);
        await using var agent = new RowProbe(store, new CaughtUpLogger(new CapturingLogger<RowProbe>()))
        {
            MaxUnsavedRows = 1,
        };
        try
        {
            agent.Issue("held");
            await store.FirstHeld.WaitAsync(Watchdog);
            var user = () => agent.SendAsync([Text("refused")]).AsTask();
            await user.Should().ThrowAsync<TranscriptStoreUnresponsiveException>("non-vacuity: input is refused");

            var send = () => agent.SendAsync(MessagesFrom(source)).AsTask();
            var trySend = () => agent.TrySendAsync(MessagesFrom(source)).AsTask();
            if (taken)
            {
                await send.Should().NotThrowAsync();
                (await trySend()).Should().NotBeNull("the queue has room");
                agent.QueuedInputCount.Should().Be(2);
            }
            else
            {
                await send.Should().ThrowAsync<TranscriptStoreUnresponsiveException>();
                await trySend.Should().ThrowAsync<TranscriptStoreUnresponsiveException>();
                agent.QueuedInputCount.Should().Be(0);
            }
        }
        finally
        {
            store.Release();
        }
    }

    [Fact]
    public async Task A_deferred_placeholder_held_by_the_store_counts_toward_the_limit_and_refuses_both_sends()
    {
        // A deferred tool's placeholder is a row like any other, but it was saved outside the count, so a store
        // holding it let new input in at the limit (#1038).
        const string Thread = "held-placeholder-thread";
        var store = new AppendGateStore(
            new InMemoryConversationStore(),
            holds: row => row.MessageType == nameof(ToolCallResultMessage)
        );
        var registry = new FunctionRegistry().AddFunction(
            new FunctionContract
            {
                Name = "Later",
                Description = "Answers later",
                Parameters = [],
            },
            (_, _, _) => Task.FromResult<ToolHandlerResult>(new ToolHandlerResult.Deferred())
        );
        await using var agent = new MultiTurnAgentLoop(
            Model(
                new ToolCallMessage
                {
                    ToolCallId = "later-1",
                    FunctionName = "Later",
                    FunctionArgs = "{}",
                    Role = Role.Assistant,
                },
                new TextMessage { Text = "waiting", Role = Role.Assistant }
            ),
            registry,
            Thread,
            store: store,
            logger: new CapturingLogger<MultiTurnAgentLoop>()
        )
        {
            MaxUnsavedRows = 1,
        };
        // The store holds the placeholder before the agent has counted it: it is counted once its write returns.
        // Probing before then would find nothing waiting, so the probe waits for the count, not the store.
        var placeholderCounted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.IssuedSaveTrackedForTest = () =>
        {
            if (store.FirstHeld.IsCompleted)
            {
                _ = placeholderCounted.TrySetResult();
            }
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = agent.RunAsync(cts.Token);
        try
        {
            _ = await agent.SendAsync([Text("start")]);
            await placeholderCounted.Task.WaitAsync(Watchdog, cts.Token);
            // The rows before it may still be leaving the count; the held placeholder cannot.
            await Wait.UntilAsync(
                () => agent.UnsavedRowsForTest == 1,
                "only the held placeholder is waiting",
                Watchdog,
                cancellationToken: cts.Token
            );
            // The placeholder waits its turn, so every row before it is saved: it is the one row waiting.
            (await store.LoadMessagesAsync(Thread, cts.Token))
                .Select(row => row.MessageType)
                .Should()
                .Equal([nameof(TextMessage), nameof(ToolCallMessage)], "non-vacuity: only the placeholder waits");

            var send = () => agent.SendAsync([Text("refused")]).AsTask();
            (await send.Should().ThrowAsync<TranscriptStoreUnresponsiveException>()).Which.UnsavedRows.Should().Be(1);
            var trySend = () => agent.TrySendAsync([Text("refused too")]).AsTask();
            await trySend.Should().ThrowAsync<TranscriptStoreUnresponsiveException>();
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_peer_message_to_a_loop_that_refuses_new_input_is_recorded_as_a_refusal_to_retry()
    {
        // The loop's collaboration endpoint let the refusal escape, and the messenger recorded any escape as a
        // delivery error, which tells the sender not to try again. The store catches up by itself (#1038).
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: _ => true);
        await using var target = new RowProbe(store, new CaughtUpLogger(new CapturingLogger<RowProbe>()))
        {
            MaxUnsavedRows = 1,
        };
        try
        {
            target.Issue("held");
            await store.FirstHeld.WaitAsync(Watchdog);
            var bundle = new AgentCollaborationBundle("collab-1", new AgentCollaborationOptions());
            var sender = AgentCollaborationContext.ForRoot("collab-1", "agent-sender");
            _ = bundle.Directory.TryRegister(sender, "sender", AgentCollaborationStatuses.Running, new TakesAll());
            _ = bundle.Directory.TryRegister(
                sender.CreateChild("agent-target", AgentKind.SubAgent, "target", "the target"),
                "target",
                AgentCollaborationStatuses.Running,
                new AgentLoopWriteEndpoint(target)
            );

            var dispatch = new AgentCollaborationMessenger(new AgentCollaborationSetup(bundle, sender, "sender")).Send(
                "target",
                "are you there?",
                AgentMessageType.Question
            );
            dispatch.Result.Succeeded.Should().BeTrue();
            await dispatch.Delivery.WaitAsync(Watchdog);

            var entry = bundle.Ledger.Find(dispatch.Result.MessageId!)!;
            entry.State.Should().Be(AgentMessageDeliveryState.DeliveryFailed);
            entry.ReasonCode.Should().Be(AgentCollaborationMessenger.TargetBusyRetryReasonCode);
            target.QueuedInputCount.Should().Be(0, "the refused message is not queued");
        }
        finally
        {
            store.Release();
        }
    }

    [Fact]
    public async Task A_finished_sub_agent_refusing_new_input_keeps_its_loop_and_saves_its_rows()
    {
        // A finished child is restarted to take a message. Refused there, the restart's failure cleanup disposed
        // the child's loop, and every row it still had waiting went with it (#1038).
        var holding = false;
        var childStore = new AppendGateStore(new InMemoryConversationStore(), holds: _ => Volatile.Read(ref holding));
        await using var parent = new MultiTurnAgentLoop(Model(() => "unused"), new FunctionRegistry(), "warm-parent");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (manager, child, agentId, childThread) = await FinishedChildBehindItsStoreAsync(
            parent,
            childStore,
            () => Volatile.Write(ref holding, true),
            cts.Token
        );
        try
        {
            child.MaxUnsavedRows = 1;

            var refused = () =>
                manager.SendMessageAsync(agentId, "Once more", runInBackground: false, cts.Token).WaitAsync(Watchdog);
            await refused.Should().ThrowAsync<TranscriptStoreUnresponsiveException>();

            childStore.Release();
            (await SaveWait.StoredTextsEventuallyAsync(childStore, childThread, 4, cts.Token))
                .Should()
                .Equal(["Look it up", "child done", "And then?", "child done"], "the rows it had waiting are saved");

            // Taken again once its store has caught up, by the same loop: nothing was torn down to refuse.
            await Wait.UntilAsync(
                () => manager.ListAgents().Single().Status == SubAgentStatus.Completed,
                "the child is still finished",
                Watchdog,
                cancellationToken: cts.Token
            );
            (await manager.SendMessageAsync(agentId, "Once more", runInBackground: false, cts.Token))
                .Should()
                .Contain("child done");
            manager.TryGetAgent(agentId, out var after).Should().BeTrue();
            after.Should().BeSameAs(child, "the warm child kept its loop");
        }
        finally
        {
            childStore.Release();
            await Wait.ForTeardownAsync(manager, "the sub-agent manager under test");
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_finished_sub_agent_is_not_released_while_a_row_waits_to_be_saved_and_is_once_it_is_saved()
    {
        // The idle sweep frees a finished child's loop and then disposes its store. Freed with a row still waiting,
        // that row got only the dispose's last few attempts, and was lost if the store was still down then.
        var holding = false;
        var childStore = new AppendGateStore(new InMemoryConversationStore(), holds: _ => Volatile.Read(ref holding));
        await using var parent = new MultiTurnAgentLoop(
            Model(() => "unused"),
            new FunctionRegistry(),
            "release-parent"
        );
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (manager, child, agentId, childThread) = await FinishedChildBehindItsStoreAsync(
            parent,
            childStore,
            () => Volatile.Write(ref holding, true),
            cts.Token
        );
        try
        {
            (await manager.ReleaseFinishedAgentsAsync(DateTimeOffset.MaxValue, cts.Token))
                .Should()
                .Be(0, "rows of its transcript are still waiting to be saved");
            manager.TryGetAgent(agentId, out var kept).Should().BeTrue();
            kept.Should().BeSameAs(child, "the child kept its loop");

            childStore.Release();
            (await SaveWait.StoredTextsEventuallyAsync(childStore, childThread, 4, cts.Token))
                .Should()
                .Equal(["Look it up", "child done", "And then?", "child done"]);
            await Wait.UntilAsync(
                async () => await manager.ReleaseFinishedAgentsAsync(DateTimeOffset.MaxValue, cts.Token) == 1,
                "the child is released once its rows are saved",
                Watchdog,
                cancellationToken: cts.Token
            );
            manager.TryGetAgent(agentId, out var released).Should().BeTrue();
            released.Should().NotBeSameAs(child, "the released child's loop was freed");
        }
        finally
        {
            childStore.Release();
            await Wait.ForTeardownAsync(manager, "the sub-agent manager under test");
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_sub_agent_takes_its_parents_unsaved_row_limit_so_a_focused_send_is_refused_at_it()
    {
        // A host sets the limit on the root agents it builds. A child, sent to directly from a focused view, kept
        // the default instead, so it went on taking input far past the configured limit (#1038).
        var holding = false;
        var childStore = new AppendGateStore(new InMemoryConversationStore(), holds: _ => Volatile.Read(ref holding));
        await using var parent = new MultiTurnAgentLoop(Model(() => "unused"), new FunctionRegistry(), "limit-parent")
        {
            MaxUnsavedRows = 1,
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (manager, child, _, _) = await FinishedChildBehindItsStoreAsync(
            parent,
            childStore,
            () => Volatile.Write(ref holding, true),
            cts.Token
        );
        try
        {
            var focused = () => child.SendAsync([Text("focused")]).AsTask();

            var refused = (await focused.Should().ThrowAsync<TranscriptStoreUnresponsiveException>()).Which;
            refused.Limit.Should().Be(1, "the child uses the limit its parent was given");
        }
        finally
        {
            childStore.Release();
            await Wait.ForTeardownAsync(manager, "the sub-agent manager under test");
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_refused_foreground_follow_up_leaves_a_running_background_child_relaying_its_result()
    {
        // A background child relays its result to the parent when its run ends. A foreground follow-up turned that
        // relay off before the child refused it, so the parent never got the result of the run still going.
        const string ParentThread = "relay-parent-thread";
        var parentStore = new InMemoryConversationStore();
        await using var parent = new MultiTurnAgentLoop(
            Model(() => "noted"),
            new FunctionRegistry(),
            ParentThread,
            store: parentStore
        )
        {
            MaxUnsavedRows = 1,
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = parent.RunAsync(cts.Token);
        var childStore = new AppendGateStore(new InMemoryConversationStore(), holds: _ => true);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var templates = new Dictionary<string, SubAgentTemplate>
        {
            ["helper"] = new()
            {
                SystemPrompt = "You help.",
                AgentFactory = () => GatedModel(answer.Task, "child done"),
                ConversationStoreFactory = _ => childStore,
            },
        };
        var manager = new SubAgentManager(
            parent,
            [],
            new Dictionary<string, ToolHandler>(),
            new SubAgentOptions { Templates = templates },
            new MutableSubAgentTemplateSource(templates)
        );
        try
        {
            _ = await manager.SpawnAsync("helper", "Look it up", runInBackground: true, ct: cts.Token);
            var agentId = manager.ListAgents().Single().AgentId;
            await childStore.FirstHeld.WaitAsync(Watchdog, cts.Token);
            manager.ListAgents().Single().Status.Should().Be(SubAgentStatus.Running, "non-vacuity: the run is going");

            var followUp = () =>
                manager.SendMessageAsync(agentId, "Once more", runInBackground: false, cts.Token).WaitAsync(Watchdog);
            await followUp.Should().ThrowAsync<TranscriptStoreUnresponsiveException>("the child's store holds its row");

            childStore.Release();
            answer.SetResult();
            (await StoredRowsEventuallyAsync(parentStore, ParentThread, 2, cts.Token))
                .Should()
                .Equal(
                    [NotifyKinds.SubAgentCompletion, "noted"],
                    "the running child's result still reaches the parent"
                );
        }
        finally
        {
            childStore.Release();
            _ = answer.TrySetResult();
            await Wait.ForTeardownAsync(manager, "the sub-agent manager under test");
            await cts.CancelAsync();
        }
    }

    /// <summary>A model that answers every request with <paramref name="reply"/> once <paramref name="gate"/> opens.</summary>
    private static IStreamingAgent GatedModel(Task gate, string reply)
    {
        var model = new Mock<IStreamingAgent>();
        _ = model
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(async () =>
            {
                await gate.ConfigureAwait(false);
                return Stream(new TextMessage { Text = reply, Role = Role.Assistant });
            });
        return model.Object;
    }

    /// <summary>
    /// Spawns a sub-agent of <paramref name="parent"/> and runs it twice. The second run starts after
    /// <paramref name="hold"/>, so it completes with its rows still held by <paramref name="childStore"/>: a warm
    /// child, finished, whose store is behind.
    /// </summary>
    private static async Task<(
        SubAgentManager Manager,
        MultiTurnAgentBase Child,
        string AgentId,
        string ChildThread
    )> FinishedChildBehindItsStoreAsync(
        MultiTurnAgentLoop parent,
        AppendGateStore childStore,
        Action hold,
        CancellationToken ct
    )
    {
        var templates = new Dictionary<string, SubAgentTemplate>
        {
            ["helper"] = new()
            {
                SystemPrompt = "You help.",
                AgentFactory = () => Model(() => "child done"),
                ConversationStoreFactory = _ => childStore,
            },
        };
        var manager = new SubAgentManager(
            parent,
            [],
            new Dictionary<string, ToolHandler>(),
            new SubAgentOptions { Templates = templates },
            new MutableSubAgentTemplateSource(templates)
        );
        (await manager.SpawnAsync("helper", "Look it up", ct: ct)).Should().Contain("child done");
        var spawned = manager.ListAgents().Single();
        manager.TryGetAgent(spawned.AgentId, out var agent).Should().BeTrue();
        var child = (MultiTurnAgentBase)agent!;

        var clock = new SaveWaitTestClock();
        child.SaveWaitClock = clock;
        child.IssuedSavesWaitBudget = Budget;
        var probe = new RunCompletionProbe<bool>(child, _ => Task.FromResult(true));
        SubAgentState? settling = null;
        manager.AfterSettlingRunCompletionForTest = (state, _) =>
        {
            settling = state;
            return Task.CompletedTask;
        };
        hold();
        var second = manager.SendMessageAsync(spawned.AgentId, "And then?", runInBackground: false, ct);
        await clock.RunOutAsync(Budget, probe, publishedBefore: 0, ct);
        (await second.WaitAsync(Watchdog, ct)).Should().Contain("child done");
        await Wait.UntilAsync(
            () => manager.ListAgents().Single().Status == SubAgentStatus.Completed,
            "the child's second run is finished",
            Watchdog,
            cancellationToken: ct
        );
        // Settled too, so only what it holds can keep it from being released.
        await Wait.UntilAsync(
            () => settling is { IsSettled: true },
            "the child's second run has settled",
            Watchdog,
            cancellationToken: ct
        );
        manager.AfterSettlingRunCompletionForTest = null;
        (await SaveWait.StoredTextsAsync(childStore, spawned.ThreadId, ct))
            .Should()
            .Equal(["Look it up", "child done"], "non-vacuity: the second run's rows are still held");

        return (manager, child, spawned.AgentId, spawned.ThreadId);
    }

    private const string UserText = "user-text";
    private const string PeerMessage = "peer-message";
    private const string ReportWithNewInput = "report-with-new-input";

    /// <summary>The input a source sends: a notice of that kind, or text, a peer's message, or a report with text.</summary>
    private static List<IMessage> MessagesFrom(string source) =>
        source switch
        {
            UserText => [Text("new input")],
            PeerMessage =>
            [
                new AgentMessage
                {
                    MessageId = "peer-1",
                    AgentMessageType = AgentMessageType.Steer,
                    FromAgentId = "agent-peer",
                    FromName = "peer",
                    Body = "look again",
                },
            ],
            ReportWithNewInput =>
            [
                new NotifyMessage { NotifyKind = NotifyKinds.SubAgentCompletion, Label = "done" },
                Text("and also this"),
            ],
            _ => [new NotifyMessage { NotifyKind = source, Label = "report" }],
        };

    /// <summary>A collaboration endpoint that takes every message, for the sender of a peer message.</summary>
    private sealed class TakesAll : IAgentWriteEndpoint
    {
        public ValueTask<AgentDeliveryOutcome> DeliverAsync(
            AgentMessage message,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult(new AgentDeliveryOutcome(AgentDeliveryDisposition.Delivered));
    }

    /// <summary>A model that answers the requests it gets with <paramref name="replies"/> in turn, then the last.</summary>
    private static IStreamingAgent Model(params IMessage[] replies)
    {
        var calls = -1;
        var model = new Mock<IStreamingAgent>();
        _ = model
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(() =>
                Task.FromResult(Stream(replies[Math.Min(Interlocked.Increment(ref calls), replies.Length - 1)]))
            );
        return model.Object;
    }

    /// <summary>A model that answers every request with one text, taken from <paramref name="reply"/>.</summary>
    private static IStreamingAgent Model(Func<string> reply)
    {
        var model = new Mock<IStreamingAgent>();
        _ = model
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(() => Task.FromResult(Stream(new TextMessage { Text = reply(), Role = Role.Assistant })));
        return model.Object;
    }

    private static async IAsyncEnumerable<IMessage> Stream(IMessage message)
    {
        await Task.Yield();
        yield return message;
    }

    /// <summary>The thread's stored texts and notice kinds, in store order, once there are <paramref name="count"/>.</summary>
    private static async Task<IReadOnlyList<string>> StoredRowsEventuallyAsync(
        IConversationStore store,
        string threadId,
        int count,
        CancellationToken ct
    )
    {
        IReadOnlyList<string> rows = [];
        for (var i = 0; i < 100; i++)
        {
            rows =
            [
                .. MessagePersistenceConverter
                    .FromPersistedMessagesResilient(await store.LoadMessagesAsync(threadId, ct))
                    .Select(m =>
                        m switch
                        {
                            TextMessage text => text.Text,
                            NotifyMessage notice => notice.NotifyKind,
                            _ => null,
                        }
                    )
                    .OfType<string>(),
            ];
            if (rows.Count >= count)
            {
                break;
            }

            await Task.Delay(50, ct);
        }

        return rows;
    }

    private static TextMessage Text(string text) => new() { Text = text, Role = Role.User };

    private static bool IsHeld(PersistedMessage row) => row.MessageJson.Contains("\"held\"", StringComparison.Ordinal);

    private static IReadOnlyList<string> Texts(IEnumerable<PersistedMessage> rows) =>
        [
            .. MessagePersistenceConverter
                .FromPersistedMessagesResilient([.. rows])
                .OfType<TextMessage>()
                .Select(m => m.Text),
        ];

    /// <summary>
    /// A real agent whose run loop is never started, so the tests issue rows and placeholders exactly where a
    /// run would and nothing else writes to the store.
    /// </summary>
    private sealed class RowProbe(IConversationStore store, CaughtUpLogger logger)
        : MultiTurnAgentBase(UnsavedRowLimitTests.ThreadId, store: store, logger: logger, persistRunLedger: true)
    {
        /// <summary>Completes when the agent reports it accepts input again after refusing it.</summary>
        public Task CaughtUp => logger.CaughtUp;

        public int QueuedInputCount => InputReader.Count;

        /// <summary>Issues a row the way a run's history append does: saved in the background, in order.</summary>
        public void Issue(string text) => AddToHistory(new TextMessage { Text = text, Role = Role.Assistant }, RunId);

        public Task AppendPlaceholderAsync(string text, CancellationToken ct) =>
            AppendDeferredPlaceholderAsync(
                MessagePersistenceConverter.ToPersistedMessage(
                    new TextMessage { Text = text, Role = Role.Assistant },
                    UnsavedRowLimitTests.ThreadId,
                    RunId
                ),
                ct
            );

        protected override Task RunLoopAsync(CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    /// <summary>Forwards everything, and signals the line an episode ends with.</summary>
    private sealed class CaughtUpLogger(ILogger inner) : ILogger
    {
        private readonly TaskCompletionSource _caughtUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task CaughtUp => _caughtUp.Task;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            if (formatter(state, exception).Contains("accepts input again", StringComparison.Ordinal))
            {
                _ = _caughtUp.TrySetResult();
            }
        }
    }
}
