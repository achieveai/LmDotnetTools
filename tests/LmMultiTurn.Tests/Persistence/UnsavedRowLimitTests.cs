using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmMultiTurn;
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

        static async IAsyncEnumerable<IMessage> Stream(IMessage message)
        {
            await Task.Yield();
            yield return message;
        }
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
