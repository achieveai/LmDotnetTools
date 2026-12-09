using System.Runtime.CompilerServices;
using System.Text.Json;
using AchieveAi.LmDotnetTools.CopilotSdkProvider.Agents;
using AchieveAi.LmDotnetTools.CopilotSdkProvider.Configuration;
using AchieveAi.LmDotnetTools.CopilotSdkProvider.Models;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmLifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.ClientTools;
using AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmTestUtils.Logging;
using FluentAssertions;
using LmMultiTurn.Tests.Persistence;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace LmMultiTurn.Tests;

public class CopilotAgentLoopTests : LoggingTestBase
{
    public CopilotAgentLoopTests(ITestOutputHelper output)
        : base(output) { }

    /// <summary>
    /// Emits an incremental text chunk, a thought chunk, a tool_call + tool_call_update,
    /// then the synthetic session/prompt/completed terminator. Ensures the event
    /// translator produces TextUpdate -> TextMessage, reasoning deltas, and tool
    /// messages in the expected order.
    /// </summary>
    [Fact]
    public async Task ExecuteRunAsync_MapsAcpSessionUpdates_ToMessages()
    {
        var fakeClient = new FakeCopilotClient(
            sessionId: "sess_copilot_1",
            events:
            [
                SessionUpdate(
                    "sess_copilot_1",
                    """
                    {"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"Thinking..."}}
                    """
                ),
                SessionUpdate(
                    "sess_copilot_1",
                    """
                    {"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hel"}}
                    """
                ),
                SessionUpdate(
                    "sess_copilot_1",
                    """
                    {"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"lo"}}
                    """
                ),
                SessionUpdate(
                    "sess_copilot_1",
                    """
                    {"sessionUpdate":"tool_call","toolCallId":"tool_1","title":"calculate","rawInput":{"a":2,"b":5}}
                    """
                ),
                SessionUpdate(
                    "sess_copilot_1",
                    """
                    {"sessionUpdate":"tool_call_update","toolCallId":"tool_1","status":"completed","content":[{"type":"text","text":"10"}]}
                    """
                ),
                PromptCompleted("""{"usage":{"inputTokens":4,"outputTokens":2,"cachedInputTokens":1}}"""),
            ]
        );

        await using var loop = new CopilotAgentLoop(
            new CopilotSdkOptions(),
            threadId: "thread-copilot-1",
            clientFactory: (_, _) => fakeClient,
            logger: LoggerFactory.CreateLogger<CopilotAgentLoop>()
        );

        using var cts = new CancellationTokenSource();
        _ = loop.RunAsync(cts.Token);

        var input = new UserInput([new TextMessage { Role = Role.User, Text = "say hello" }]);

        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(input, cts.Token))
        {
            messages.Add(msg);
        }

        messages.OfType<RunAssignmentMessage>().Should().ContainSingle();

        messages.OfType<TextUpdateMessage>().Select(m => m.Text).Should().ContainInOrder("Hel", "lo");
        messages.OfType<TextMessage>().Should().ContainSingle(m => m.Text == "Hello");

        messages
            .OfType<ReasoningUpdateMessage>()
            .Should()
            .ContainSingle(m => m.Reasoning == "Thinking..." && m.Visibility == ReasoningVisibility.Summary);
        messages.OfType<ReasoningMessage>().Should().ContainSingle(m => m.Reasoning == "Thinking...");

        messages
            .OfType<ToolCallMessage>()
            .Should()
            .ContainSingle(m =>
                m.ToolCallId == "tool_1"
                && m.FunctionName == "calculate"
                && m.ExecutionTarget == ExecutionTarget.ProviderServer
            );
        messages
            .OfType<ToolCallResultMessage>()
            .Should()
            .ContainSingle(m =>
                m.ToolCallId == "tool_1" && !m.IsError && m.Result.Contains("10", StringComparison.Ordinal)
            );

        messages
            .OfType<UsageMessage>()
            .Should()
            .ContainSingle(m =>
                m.Usage.PromptTokens == 4
                && m.Usage.CompletionTokens == 2
                && m.Usage.InputTokenDetails!.CachedTokens == 1
            );

        messages.OfType<RunCompletedMessage>().Should().ContainSingle(m => !m.IsError);

        messages
            .Where(m =>
                m
                    is TextMessage
                        or TextUpdateMessage
                        or ReasoningMessage
                        or ReasoningUpdateMessage
                        or ToolCallMessage
                        or ToolCallResultMessage
                        or UsageMessage
            )
            .Should()
            .OnlyContain(m => m.MessageOrderIdx.HasValue);

        await cts.CancelAsync();
    }

    /// <summary>
    /// tool_call_update with status=failed must surface as an errored ToolCallResultMessage
    /// carrying the copilot_tool_failed error code.
    /// </summary>
    [Fact]
    public async Task ExecuteRunAsync_ToolCallFailure_ProducesErrorResult()
    {
        var fakeClient = new FakeCopilotClient(
            sessionId: "sess_tool_fail",
            events:
            [
                SessionUpdate(
                    "sess_tool_fail",
                    """
                    {"sessionUpdate":"tool_call","toolCallId":"t1","title":"broken","rawInput":{}}
                    """
                ),
                SessionUpdate(
                    "sess_tool_fail",
                    """
                    {"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"failed","content":[{"type":"text","text":"kaboom"}]}
                    """
                ),
                PromptCompleted("""{"usage":{"inputTokens":1,"outputTokens":0}}"""),
            ]
        );

        await using var loop = new CopilotAgentLoop(
            new CopilotSdkOptions(),
            threadId: "thread-copilot-tool-fail",
            clientFactory: (_, _) => fakeClient,
            logger: LoggerFactory.CreateLogger<CopilotAgentLoop>()
        );

        using var cts = new CancellationTokenSource();
        _ = loop.RunAsync(cts.Token);

        var input = new UserInput([new TextMessage { Role = Role.User, Text = "break something" }]);

        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(input, cts.Token))
        {
            messages.Add(msg);
        }

        messages
            .OfType<ToolCallResultMessage>()
            .Should()
            .ContainSingle(m => m.ToolCallId == "t1" && m.IsError && m.ErrorCode == "copilot_tool_failed");
        messages.OfType<RunCompletedMessage>().Should().ContainSingle();

        await cts.CancelAsync();
    }

    /// <summary>
    /// Verifies that system prompt is forwarded as developerInstructions on the
    /// bridge init options, and the raw user prompt is sent via session/prompt.
    /// </summary>
    [Fact]
    public async Task ExecuteRunAsync_UsesDeveloperInstructions_AndSendsRawPromptToCopilot()
    {
        var fakeClient = new FakeCopilotClient(
            sessionId: "sess_prompt_check",
            events: [PromptCompleted("""{"usage":{"inputTokens":1,"outputTokens":1}}""")]
        );

        await using var loop = new CopilotAgentLoop(
            new CopilotSdkOptions(),
            threadId: "thread-copilot-prompt",
            systemPrompt: "developer prompt goes here",
            clientFactory: (_, _) => fakeClient,
            logger: LoggerFactory.CreateLogger<CopilotAgentLoop>()
        );

        using var cts = new CancellationTokenSource();
        _ = loop.RunAsync(cts.Token);

        var input = new UserInput([new TextMessage { Role = Role.User, Text = "user question" }]);

        await foreach (var _ in loop.ExecuteRunAsync(input, cts.Token)) { }

        fakeClient.LastStartOptions.Should().NotBeNull();
        fakeClient.LastStartOptions!.DeveloperInstructions.Should().Be("developer prompt goes here");
        fakeClient.LastRunInput.Should().Be("user question");

        await cts.CancelAsync();
    }

    /// <summary>
    /// When the underlying client extracts a Copilot session id, it must be persisted
    /// under the copilot_session_id property on the thread metadata.
    /// </summary>
    [Fact]
    public async Task ExecuteRunAsync_PersistsCopilotSessionId_ToThreadMetadata()
    {
        var fakeClient = new FakeCopilotClient(
            sessionId: "sess_persist_1",
            events:
            [
                SessionUpdate(
                    "sess_persist_1",
                    """
                    {"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Ack"}}
                    """
                ),
                PromptCompleted("""{"usage":{"inputTokens":1,"outputTokens":1}}"""),
            ]
        );

        var store = new InMemoryConversationStore();
        await using var loop = new CopilotAgentLoop(
            new CopilotSdkOptions(),
            threadId: "thread-copilot-persist-1",
            store: store,
            clientFactory: (_, _) => fakeClient,
            logger: LoggerFactory.CreateLogger<CopilotAgentLoop>()
        );

        using var cts = new CancellationTokenSource();
        _ = loop.RunAsync(cts.Token);

        var input = new UserInput([new TextMessage { Role = Role.User, Text = "hello" }]);

        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(input, cts.Token))
        {
            messages.Add(msg);
        }

        // Allow async metadata persistence to complete after RunCompletedMessage
        await Task.Delay(500);

        messages.OfType<RunCompletedMessage>().Should().ContainSingle(m => !m.IsError);
        var metadata = await store.LoadMetadataAsync("thread-copilot-persist-1", CancellationToken.None);
        metadata.Should().NotBeNull();
        metadata!.Properties.Should().NotBeNull();
        metadata.Properties!.TryGetValue("copilot_session_id", out var copilotSessionId).Should().BeTrue();
        copilotSessionId?.ToString().Should().Be("sess_persist_1");

        await cts.CancelAsync();
    }

    [Fact]
    public async Task A_failed_turn_on_a_store_that_never_finishes_a_save_still_reports_its_error_within_the_budget()
    {
        // Nothing stops this run, so only the save-wait budget keeps a store that never answers from holding the
        // failed run's end for good.
        var fakeClient = new FakeCopilotClient(
            sessionId: "sess_hung_store",
            events: [],
            failWith: new InvalidOperationException("bridge crashed")
        );
        var inner = new InMemoryConversationStore();
        var store = new AppendGateStore(inner, holds: _ => true);
        var logger = new CapturingLogger<CopilotAgentLoop>();
        await using var loop = new CopilotAgentLoop(
            new CopilotSdkOptions(),
            threadId: "thread-copilot-hung-store",
            store: store,
            clientFactory: (_, _) => fakeClient,
            logger: logger,
            persistRunLedger: true,
            lifecycleServices: new MultiTurnLifecycleServices { LifecycleStore = inner }
        );
        var budget = TimeSpan.FromMilliseconds(200);
        loop.IssuedSavesWaitBudget = budget;
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        var probe = new RunCompletionProbe<(RunStatus? Ledger, string? Lifecycle)>(
            loop,
            async c =>
                (
                    (await inner.LoadRunLedgerAsync(c.CompletedRunId))?.Status,
                    (await inner.LoadRunLifecycleAsync(c.CompletedRunId))?.Outcome
                )
        );
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = loop.RunAsync(cts.Token);
        try
        {
            var run = SaveWait.RunAsync(loop, "hello", cts.Token);
            // Held until the configured budget runs out on the test's clock, and not a moment less.
            await clock.RunOutAsync(budget, probe, publishedBefore: 0, cts.Token);
            var completed = await run.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);

            store.FirstHeld.IsCompleted.Should().BeTrue("non-vacuity: the user row's save was still unfinished");
            completed.IsError.Should().BeTrue();
            completed.ErrorMessage.Should().Be("bridge crashed");
            var published = probe.Published.Should().ContainSingle().Subject;
            published
                .Observed.Should()
                .Be(
                    (RunStatus.Errored, LifecycleRunOutcomes.Error),
                    "the failed run's terminal state is written before its completion goes out"
                );
            logger
                .WarningCount(SaveWait.Unfinished)
                .Should()
                .Be(1, "the failed run waited for the held save, then said so");

            // The held save was not abandoned: once the store answers, the turn's input lands.
            store.Release();
            (await SaveWait.StoredTextsEventuallyAsync(inner, "thread-copilot-hung-store", 1, cts.Token))
                .Should()
                .Contain("hello");
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_failed_turn_stopped_while_it_waits_for_its_row_saves_is_never_reported_completed()
    {
        // The error path used to complete the run on no token at all, so a stop that landed during its save wait
        // was ignored: once the budget ran out the stopped run was still reported completed (#1039).
        var fakeClient = new FakeCopilotClient(
            sessionId: "sess_stopped_error",
            events: [],
            failWith: new InvalidOperationException("bridge crashed")
        );
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: _ => true);
        var logger = new CapturingLogger<CopilotAgentLoop>();
        await using var loop = new CopilotAgentLoop(
            new CopilotSdkOptions(),
            threadId: "thread-copilot-stopped-error",
            store: store,
            clientFactory: (_, _) => fakeClient,
            logger: logger
        );
        var budget = TimeSpan.FromMilliseconds(200);
        loop.IssuedSavesWaitBudget = budget;
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        var probe = new RunCompletionProbe<bool>(loop, _ => Task.FromResult(true));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = loop.RunAsync(cts.Token);
        try
        {
            _ = Task.Run(() => SaveWait.RunAsync(loop, "hello", cts.Token), cts.Token);
            await probe.Waiting.WaitAsync(cts.Token);
            await clock.NextTimerAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5), cts.Token);

            // The stop is requested, then the budget runs out: a wait the stop did not reach would now go ahead.
            var stop = loop.StopAsync(TimeSpan.FromSeconds(5));
            clock.Advance(budget);
            await stop;
            try
            {
                await running;
            }
            catch (OperationCanceledException) { }

            store.FirstHeld.IsCompleted.Should().BeTrue("non-vacuity: the user row's save was still unfinished");
            probe.Published.Should().BeEmpty("a stopped run must not be reported completed, failed or not");
            logger
                .WarningCount("copilot.turn.complete_on_error")
                .Should()
                .Be(0, "a stop is not a failure to complete the run");
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task RunCompletionWrite_KeepsAPropertyAnotherWriterSetBetweenItsReadAndItsWrite()
    {
        // The override records the Copilot session id after the base end-of-run write; a
        // read-then-save there erases whatever another writer (usage, tier view, todo board) set in
        // between.
        const string threadId = "thread-copilot-interleaved-writer";
        var fakeClient = new FakeCopilotClient(
            sessionId: "sess_interleaved",
            events:
            [
                SessionUpdate(
                    "sess_interleaved",
                    """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Ack"}}"""
                ),
                PromptCompleted("""{"usage":{"inputTokens":1,"outputTokens":1}}"""),
            ]
        );
        var store = new InterleavingMetadataWriterStore(new InMemoryConversationStore(), threadId);

        await using (
            var loop = new CopilotAgentLoop(
                new CopilotSdkOptions(),
                threadId: threadId,
                store: store,
                clientFactory: (_, _) => fakeClient,
                logger: LoggerFactory.CreateLogger<CopilotAgentLoop>()
            )
        )
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _ = loop.RunAsync(cts.Token);
            var input = new UserInput([new TextMessage { Role = Role.User, Text = "hello" }]);
            await foreach (var _ in loop.ExecuteRunAsync(input, cts.Token)) { }
        } // disposing waits for the run task, so the end-of-run writes have landed

        var metadata = await store.LoadMetadataAsync(threadId);
        metadata!.Properties.Should().ContainKey("copilot_session_id", "non-vacuity: the override's write ran");
        store.Injections.Should().BePositive("non-vacuity: another writer landed right before it");
        metadata
            .Properties.Should()
            .ContainKey(InterleavingMetadataWriterStore.OtherWriterKey)
            .WhoseValue.Should()
            .Be(store.Injections, "the end-of-run writes must keep what the other writer set last");
    }

    /// <summary>
    /// Regression guard for issue #246: mirrors the Codex counterpart. The client-facing
    /// AskUserQuestion/NotifyClient tools are registered ONLY by <see cref="MultiTurnAgentLoop"/>'s
    /// own constructor. <see cref="CopilotAgentLoop"/> instead bridges whatever a caller explicitly
    /// hands it via <see cref="FunctionRegistry"/> into dynamic tool specs sent to the Copilot CLI.
    /// This locks down that CopilotAgentLoop's OWN construction path never injects these two
    /// client-only tool names itself.
    /// </summary>
    [Fact]
    public async Task ExecuteRunAsync_DoesNotAdvertiseAskUserQuestionOrNotifyClient_AsDynamicTools()
    {
        var fakeClient = new FakeCopilotClient(
            sessionId: "sess_no_client_tools",
            events: [PromptCompleted("""{"usage":{"inputTokens":1,"outputTokens":1}}""")]
        );

        var registry = new FunctionRegistry();
        _ = registry.AddFunction(
            new FunctionContract
            {
                Name = "ordinary_tool",
                Description = "An ordinary tool",
                Parameters = [],
            },
            (_, _, _) => Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("ok"))
        );

        await using var loop = new CopilotAgentLoop(
            new CopilotSdkOptions(),
            functionRegistry: registry,
            enabledTools: null,
            threadId: "thread-copilot-no-client-tools",
            clientFactory: (_, _) => fakeClient,
            logger: LoggerFactory.CreateLogger<CopilotAgentLoop>()
        );

        using var cts = new CancellationTokenSource();
        _ = loop.RunAsync(cts.Token);

        var input = new UserInput([new TextMessage { Role = Role.User, Text = "hello" }]);

        await foreach (var _ in loop.ExecuteRunAsync(input, cts.Token)) { }

        fakeClient.LastStartOptions.Should().NotBeNull();
        var toolNames = fakeClient.LastStartOptions!.Tools?.Select(t => t.Name).ToList() ?? [];
        toolNames.Should().Contain("ordinary_tool", "the explicitly registered tool must still bridge through");
        toolNames
            .Should()
            .NotContain(
                AskUserQuestionToolProvider.ToolName,
                "CopilotAgentLoop must never advertise the client-only AskUserQuestion tool itself"
            );
        toolNames
            .Should()
            .NotContain(
                NotifyClientToolProvider.ToolName,
                "CopilotAgentLoop must never advertise the client-only NotifyClient tool itself"
            );

        await cts.CancelAsync();
    }

    // --- Helpers ---

    private static CopilotTurnEventEnvelope SessionUpdate(string sessionId, string updateJson)
    {
        using var updateDoc = JsonDocument.Parse(updateJson);
        var updateElement = updateDoc.RootElement;

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "session/update");
            writer.WriteString("sessionId", sessionId);
            writer.WritePropertyName("update");
            updateElement.WriteTo(writer);
            writer.WriteEndObject();
        }

        using var envelopeDoc = JsonDocument.Parse(stream.ToArray());
        var element = envelopeDoc.RootElement.Clone();

        return new CopilotTurnEventEnvelope
        {
            Type = "event",
            Event = element,
            RequestId = Guid.NewGuid().ToString("N"),
            SessionId = sessionId,
        };
    }

    private static CopilotTurnEventEnvelope PromptCompleted(string innerJson)
    {
        using var innerDoc = JsonDocument.Parse(innerJson);
        var inner = innerDoc.RootElement;

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "session/prompt/completed");
            foreach (var property in inner.EnumerateObject())
            {
                property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var envelopeDoc = JsonDocument.Parse(stream.ToArray());
        var element = envelopeDoc.RootElement.Clone();

        return new CopilotTurnEventEnvelope
        {
            Type = "event",
            Event = element,
            RequestId = Guid.NewGuid().ToString("N"),
            SessionId = null,
        };
    }

    private sealed class FakeCopilotClient : ICopilotSdkClient
    {
        private readonly string _sessionId;
        private readonly IReadOnlyList<CopilotTurnEventEnvelope> _events;
        private readonly Exception? _failWith;

        /// <summary>Replays <paramref name="events"/>, then throws <paramref name="failWith"/> if set, like a bridge crashing mid-turn.</summary>
        public FakeCopilotClient(
            string sessionId,
            IReadOnlyList<CopilotTurnEventEnvelope> events,
            Exception? failWith = null
        )
        {
            _sessionId = sessionId;
            _events = events;
            _failWith = failWith;
        }

        public CopilotBridgeInitOptions? LastStartOptions { get; private set; }

        public string? LastRunInput { get; private set; }

        public bool IsRunning { get; private set; }

        public string? CurrentCopilotSessionId { get; private set; }

        public string DependencyState => "ready";

        public void ConfigureDynamicToolExecutor(
            Func<CopilotDynamicToolCallRequest, CancellationToken, Task<CopilotDynamicToolCallResponse>>? executor
        ) { }

        public Task StartOrResumeSessionAsync(CopilotBridgeInitOptions options, CancellationToken ct = default)
        {
            IsRunning = true;
            LastStartOptions = options;
            CurrentCopilotSessionId = _sessionId;
            return Task.CompletedTask;
        }

        public Task EnsureStartedAsync(CopilotBridgeInitOptions options, CancellationToken ct = default)
        {
            return StartOrResumeSessionAsync(options, ct);
        }

        public async IAsyncEnumerable<CopilotTurnEventEnvelope> RunStreamingAsync(
            string input,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            LastRunInput = input;
            foreach (var item in _events)
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
                await Task.Yield();
            }

            if (_failWith is not null)
            {
                throw _failWith;
            }
        }

        public Task InterruptTurnAsync(CancellationToken ct = default)
        {
            return Task.CompletedTask;
        }

        public Task ShutdownAsync(TimeSpan? timeout = null, CancellationToken ct = default)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
