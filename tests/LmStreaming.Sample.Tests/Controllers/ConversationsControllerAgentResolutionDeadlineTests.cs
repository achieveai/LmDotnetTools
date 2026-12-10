using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Threading.Channels;
using AchieveAi.LmDotnetTools.LmCore.Identity;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.Tests.Agents;
using LmStreaming.Sample.Tests.Services;
using LmStreaming.Sample.Tests.TestDoubles;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace LmStreaming.Sample.Tests.Controllers;

/// <summary>
/// A REST turn's wait for its agent (the grantee handoff, the build, the sandbox refresh and the env reconcile) is
/// bounded by <see cref="ConversationsController.AgentResolutionBudget"/>, so a step that outlasts it answers the
/// 503 a caller retries on instead of outliving the caller's own timeout.
/// </summary>
/// <remarks>
/// Each slow step blocks on a gate the test holds and takes no token, which is what the synchronous agent factory and
/// the pool's per-thread lock look like from the controller. Time is a <see cref="FakeTimeProvider"/>, so the budget
/// expires when the test advances it, never on the wall clock. Each send starts off the test thread: a step left
/// outside the bound then hangs the send, and the bounded wait for it fails the test instead of blocking it.
/// </remarks>
public sealed class ConversationsControllerAgentResolutionDeadlineTests
{
    /// <summary>Real-time bound on every wait, so a regression fails the test instead of hanging the run.</summary>
    private static readonly TimeSpan SafetyTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The longest a gate the test never releases holds. Longer than <see cref="SafetyTimeout"/>, so a step left
    /// outside the bound fails the test's own wait instead of giving way first and letting the test pass.
    /// </summary>
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The budget, as a literal rather than read off the constant, so changing it fails here: it must stay below
    /// Reviewd's 120s send timeout.
    /// </summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(100);

    [Fact]
    public async Task SendMessage_answers_503_when_the_agent_outlasts_the_budget_and_the_retry_gets_the_same_build()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-slow-agent-build";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory();
        await using var pool = factory.CreatePool();
        var time = new RecordingTimeProvider();
        var controller = CreateController(store, pool, time);
        // What a runner sends, and resends unchanged after a 503: the same key on every attempt.
        var request = new SendMessageRequest { Text = "hello", IdempotencyKey = "review-run-7:turn-1" };

        try
        {
            var firstSend = StartSend(controller, threadId, request);
            await factory.Entered.WaitAsync(SafetyTimeout);
            (await time.NextArmedAsync()).Should().Be(TimeSpan.FromSeconds(100), "the deadline is armed for 100s");

            time.Advance(TimeSpan.FromSeconds(99));
            firstSend.IsCompleted.Should().BeFalse("the budget has not run out at 99s");

            time.Advance(TimeSpan.FromSeconds(1));
            AssertSandboxUnavailable(await firstSend.WaitAsync(SafetyTimeout), threadId);
        }
        finally
        {
            factory.Release();
        }

        // The identical retry finds the build the first request stopped waiting for: it was not cancelled, and no
        // second build started. The 503 admitted nothing under the key, so the retry queues the turn.
        var retry = await controller.SendMessage(threadId, request, CancellationToken.None).WaitAsync(SafetyTimeout);

        var accepted = Assert.IsType<SendMessageResponse>(Assert.IsType<AcceptedResult>(retry).Value);
        accepted.IdempotencyKeyHonored.Should().BeTrue();
        accepted.Queued.Should().BeTrue("the 503 queued nothing, so the retry's turn is the first");
        factory.Builds.Should().Be(1);
        factory.Sends.Should().Be(1);
        pool.HasAgent(threadId).Should().BeTrue();

        // The key stays bound to that one turn: a further repeat answers with the same input and queues nothing.
        var repeat = await controller.SendMessage(threadId, request, CancellationToken.None).WaitAsync(SafetyTimeout);

        var repeated = Assert.IsType<SendMessageResponse>(Assert.IsType<AcceptedResult>(repeat).Value);
        repeated.InputId.Should().Be(accepted.InputId);
        repeated.Queued.Should().BeFalse();
        factory.Sends.Should().Be(1);
    }

    /// <summary>
    /// Only the budget answers 503. A caller that hangs up mid-wait still gets the cancellation it always got, so an
    /// abort is not logged or reported as a slow sandbox.
    /// </summary>
    [Fact]
    public async Task SendMessage_still_propagates_a_request_abort_while_it_waits_for_the_agent()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-aborted-agent-wait";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory();
        await using var pool = factory.CreatePool();
        var controller = CreateController(store, pool, new FakeTimeProvider());
        using var abort = new CancellationTokenSource();

        try
        {
            var send = Task.Run(() =>
                controller.SendMessage(threadId, new SendMessageRequest { Text = "hello" }, abort.Token)
            );
            await factory.Entered.WaitAsync(SafetyTimeout);

            await abort.CancelAsync();

            var act = () => send.WaitAsync(SafetyTimeout);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            factory.Release();
        }
    }

    /// <summary>
    /// The sandbox refresh is inside the bound. A pooled agent whose sandbox session was replaced is rebuilt by the
    /// agent factory under the pool's lock, so a rebuild that outlasts the budget answers 503 too, and the retry gets
    /// the rebuilt agent.
    /// </summary>
    [Fact]
    public async Task SendMessage_answers_503_when_a_sandbox_refresh_rebuild_outlasts_the_budget()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-slow-refresh";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        // Build 1 binds sess-1, which the registry has since replaced with sess-2, so the send rebuilds (build 2).
        var factory = new GatedFactory(gatedBuild: 2);
        await using var pool = factory.CreatePool(liveSessionId: "sess-2");
        _ = pool.GetOrCreateAgent(threadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
        var time = new RecordingTimeProvider();
        var logger = new RecordingLogger();
        var controller = CreateController(store, pool, time, logger);

        try
        {
            var send = StartSend(controller, threadId);
            await factory.Entered.WaitAsync(SafetyTimeout);

            time.Advance(Budget);

            AssertSandboxUnavailable(await send.WaitAsync(SafetyTimeout), threadId);
        }
        finally
        {
            factory.Release();
        }

        // The abandoned resolution finishes the rebuild and ends without dispatching the turn it answered 503 for.
        _ = await logger.WaitForAsync(IsAbandonedResolutionEnd);
        factory.Sends.Should().Be(0, "the request answered 503, so nothing sends its turn");

        var retry = await controller
            .SendMessage(threadId, new SendMessageRequest { Text = "hello again" }, CancellationToken.None)
            .WaitAsync(SafetyTimeout);

        Assert.IsType<AcceptedResult>(retry);
        factory.Builds.Should().Be(2, "the retry took the rebuilt agent, bound to the live session");
    }

    /// <summary>
    /// The refresh carries the deadline into the pool. Its liveness probe can outlast the budget; once the probe
    /// answers that the bound session was evicted, a request that already answered 503 must neither recreate the
    /// session nor rebuild the agent, since nobody waits for either.
    /// </summary>
    [Fact]
    public async Task A_refresh_whose_liveness_probe_outlasts_the_budget_recreates_and_rebuilds_nothing()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-slow-liveness-probe";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory(gatedBuild: 0);
        var probe = new GatedLivenessProbe();
        await using var pool = factory.CreatePool(probe: probe);
        _ = pool.GetOrCreateAgent(threadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
        var time = new RecordingTimeProvider();
        var logger = new RecordingLogger();
        var controller = CreateController(store, pool, time, logger);

        try
        {
            var send = StartSend(controller, threadId);
            await probe.Entered.WaitAsync(SafetyTimeout);

            time.Advance(Budget);

            AssertSandboxUnavailable(await send.WaitAsync(SafetyTimeout), threadId);
        }
        finally
        {
            probe.Release();
        }

        var ended = await logger.WaitForAsync(IsAbandonedResolutionEnd);
        probe.Creates.Should().Be(0, "the probe answered after the deadline, so nothing recreated the session");
        factory.Builds.Should().Be(1, "nothing rebuilt the agent either");
        ended.Should().ContainSingle().Which.Message.Should().Contain("Canceled");
    }

    /// <summary>
    /// The grantee handoff is inside the bound. It reads the pool's per-thread lock, which a build still running for
    /// an earlier request holds, so a retry that arrives during that build waits in the handoff, and that wait
    /// answers 503 at the budget too. Only the one build ever runs.
    /// </summary>
    [Fact]
    public async Task SendMessage_answers_503_when_its_handoff_waits_behind_a_build_that_outlasts_the_budget()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-handoff-behind-build";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory();
        await using var pool = factory.CreatePool();
        var time = new RecordingTimeProvider();
        // A signed-in user: an app-only caller returns from the handoff before it reads the pool.
        var controller = CreateController(store, pool, time, principal: SignedIn("user-1"));

        try
        {
            var firstSend = StartSend(controller, threadId);
            await factory.Entered.WaitAsync(SafetyTimeout);
            time.Advance(Budget);
            AssertSandboxUnavailable(await firstSend.WaitAsync(SafetyTimeout), threadId);
            _ = await time.NextArmedAsync();

            var retry = StartSend(controller, threadId, "hello again");
            // The retry arms its deadline before its handoff blocks on the lock the build holds.
            _ = await time.NextArmedAsync();
            time.Advance(Budget);

            AssertSandboxUnavailable(await retry.WaitAsync(SafetyTimeout), threadId);
        }
        finally
        {
            factory.Release();
        }

        var third = await controller
            .SendMessage(threadId, new SendMessageRequest { Text = "third" }, CancellationToken.None)
            .WaitAsync(SafetyTimeout);

        Assert.IsType<AcceptedResult>(third);
        factory.Builds.Should().Be(1);
    }

    /// <summary>
    /// A request that gave up never starts a build. A retry parked on the pool's lock behind a build that then fails
    /// gets the lock with no agent pooled; it has already answered 503, so it must not start a sandbox create nobody
    /// waits for. It parks before its deadline, so only a check made once it holds the lock can stop it. The next
    /// live request builds.
    /// </summary>
    [Fact]
    public async Task A_retry_that_gave_up_behind_a_failed_build_never_starts_a_build_of_its_own()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-retry-behind-failed-build";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory(gatedBuildFault: new InvalidOperationException("simulated create failure"));
        var providers = new CallerRecordingProviders();
        await using var pool = factory.CreatePool(providers: providers);
        var time = new RecordingTimeProvider();
        var logger = new RecordingLogger();
        var controller = CreateController(store, pool, time, logger);

        try
        {
            var firstSend = StartSend(controller, threadId);
            await factory.Entered.WaitAsync(SafetyTimeout);
            _ = await time.NextArmedAsync();

            // The pool resolves the provider just before it takes the lock, so the retry's check names the thread that
            // then blocks on the lock the build holds. A blocked thread alone proves no lock: an idle pool thread is
            // blocked too. So the retry's thread must be blocked AND a monitor must have been contended since its
            // check, and nothing else between that check and the lock can block or contend. Both deadlines expire
            // only once it has.
            var retry = StartSend(controller, threadId, "hello again");
            _ = await time.NextArmedAsync();
            var parked = await providers.CheckAsync(2);
            SpinWait
                .SpinUntil(
                    () =>
                        Monitor.LockContentionCount > parked.ContentionCount
                        && (parked.Caller.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                    SafetyTimeout
                )
                .Should()
                .BeTrue("the retry is blocked on a contended lock: the pool's, which the build holds");
            time.Advance(Budget);

            AssertSandboxUnavailable(await firstSend.WaitAsync(SafetyTimeout), threadId);
            AssertSandboxUnavailable(await retry.WaitAsync(SafetyTimeout), threadId);
        }
        finally
        {
            factory.Release();
        }

        // The first resolution ends with the build's fault, a warning. The retry's ends once the lock is free and
        // it has decided whether to build, and only it logs that end at Debug.
        var retryEnded = await logger.WaitForAsync(line =>
            IsAbandonedResolutionEnd(line) && line.Level == LogLevel.Debug
        );
        factory.Builds.Should().Be(1, "the retry had given up before the lock was free, so it started no build");
        retryEnded.Should().ContainSingle().Which.Message.Should().Contain("Canceled");
        pool.HasAgent(threadId).Should().BeFalse();

        var third = await controller
            .SendMessage(threadId, new SendMessageRequest { Text = "third" }, CancellationToken.None)
            .WaitAsync(SafetyTimeout);

        Assert.IsType<AcceptedResult>(third);
        factory.Builds.Should().Be(2);
    }

    /// <summary>
    /// The env reconcile is inside the bound: a reconcile that outlasts the budget answers 503 too. The build had
    /// already finished, so its agent stays pooled for the retry.
    /// </summary>
    [Fact]
    public async Task SendMessage_answers_503_when_the_env_reconcile_outlasts_the_budget()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-slow-env-reconcile";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory(gatedBuild: 0);
        await using var pool = factory.CreatePool();
        var time = new RecordingTimeProvider();
        var env = new GatedEnvApplier();
        var logger = new RecordingLogger();
        var controller = CreateController(store, pool, time, logger, envApplier: env);

        try
        {
            var send = StartSend(controller, threadId);
            await env.Entered.WaitAsync(SafetyTimeout);

            time.Advance(Budget);

            AssertSandboxUnavailable(await send.WaitAsync(SafetyTimeout), threadId);
        }
        finally
        {
            env.Release();
        }

        // The abandoned resolution finishes the reconcile and ends without dispatching the turn.
        _ = await logger.WaitForAsync(IsAbandonedResolutionEnd);
        factory.Sends.Should().Be(0, "the request answered 503, so nothing sends its turn");
        factory.Builds.Should().Be(1);
        pool.HasAgent(threadId).Should().BeTrue();
    }

    /// <summary>
    /// A build that fails after its request answered 503 has nobody waiting on it, so its exception is logged as a
    /// warning instead of being left unobserved.
    /// </summary>
    [Fact]
    public async Task A_build_that_fails_after_the_request_gave_up_is_logged_with_its_exception()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-build-fails-late";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var fault = new InvalidOperationException("simulated create failure");
        var factory = new GatedFactory(gatedBuildFault: fault);
        await using var pool = factory.CreatePool();
        var time = new RecordingTimeProvider();
        var logger = new RecordingLogger();
        var controller = CreateController(store, pool, time, logger);

        try
        {
            var send = StartSend(controller, threadId);
            await factory.Entered.WaitAsync(SafetyTimeout);
            time.Advance(Budget);
            AssertSandboxUnavailable(await send.WaitAsync(SafetyTimeout), threadId);
        }
        finally
        {
            factory.Release();
        }

        var logged = (await logger.WaitForAsync(IsAbandonedResolutionEnd)).Single();
        logged.Level.Should().Be(LogLevel.Warning);
        logged.Exception.Should().BeSameAs(fault);
        logged.Message.Should().Contain(threadId).And.Contain("failed");
        pool.HasAgent(threadId).Should().BeFalse();

        // Only the first warnings are asserted, not how many follow: the observer is not exposed, so a count taken now
        // could miss a duplicate it logs later. The 503's warning came before the send returned; the observed fault is
        // the next warning, and the first line carrying an exception.
        var lines = logger.Snapshot();
        var warnings = lines.Where(line => line.Level == LogLevel.Warning).ToArray();
        warnings[0].Message.Should().Contain("stopped waiting for its agent");
        warnings[1].Should().BeSameAs(logged);
        lines.First(line => line.Exception is not null).Should().BeSameAs(logged);
    }

    /// <summary>
    /// A grantee's send that gives up while its handoff waits behind the owner's build leaves the owner's agent pooled.
    /// The handoff releases an idle agent bound to another user so the caller's own can be built; a request past its
    /// deadline builds nothing, so the release would only cost the owner's next turn a fresh sandbox.
    /// </summary>
    [Fact]
    public async Task A_grantee_send_that_gave_up_in_its_handoff_leaves_the_owners_agent_pooled()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-handoff-gave-up";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory();
        await using var pool = factory.CreatePool();
        var time = new RecordingTimeProvider();
        var logger = new RecordingLogger();
        var owner = CreateController(store, pool, time, logger, SignedIn("owner-1"));
        var editor = CreateController(store, pool, time, logger, SignedIn("editor-1"));

        try
        {
            var ownerSend = StartSend(owner, threadId);
            await factory.Entered.WaitAsync(SafetyTimeout);
            _ = await time.NextArmedAsync();

            // The editor's handoff reads the pool's per-thread lock, which the owner's build holds.
            var editorSend = StartSend(editor, threadId, "hello from the editor");
            _ = await time.NextArmedAsync();
            time.Advance(Budget);

            AssertSandboxUnavailable(await ownerSend.WaitAsync(SafetyTimeout), threadId);
            AssertSandboxUnavailable(await editorSend.WaitAsync(SafetyTimeout), threadId);
        }
        finally
        {
            factory.Release();
        }

        // The owner's resolution pools its agent; the editor's handoff then finds that agent idle, after its deadline.
        _ = await logger.WaitForAsync(IsAbandonedResolutionEnd, count: 2);
        pool.TryGetHandoffState(threadId, out var handoff)
            .Should()
            .BeTrue("the editor gave up, so it released nothing");
        handoff.OwnerUserId.Should().Be("owner-1");
        factory.Builds.Should().Be(1);
    }

    /// <summary>
    /// The resolution can outlive its request, so the token it observes must stay readable after the request ends. A
    /// send whose request was already aborted gives up at once; its resolution is held until the request has
    /// returned, so it starts after everything the request cleans up on its way out.
    /// </summary>
    [Fact]
    public async Task A_send_aborted_before_it_waits_leaves_its_resolution_a_readable_token()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-aborted-before-wait";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory(gatedBuild: 0);
        await using var pool = factory.CreatePool();
        var logger = new RecordingLogger();
        var controller = CreateController(store, pool, new FakeTimeProvider(), logger);
        var requestReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.AgentResolutionStartGate = () => requestReturned.Task.WaitAsync(GateTimeout);
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        var act = () => controller.SendMessage(threadId, new SendMessageRequest { Text = "hello" }, aborted.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        requestReturned.SetResult();

        var ended = (await logger.WaitForAsync(IsAbandonedResolutionEnd)).Single();
        ended.Exception.Should().BeNull("the resolution read a live token, never faulting on a disposed one");
        ended.Level.Should().Be(LogLevel.Debug);
        ended.Message.Should().Contain("Canceled", "it saw the abort and ended cancelled");
        factory.Builds.Should().Be(0);
    }

    private static bool IsAbandonedResolutionEnd(LoggedLine line) =>
        line.Message.Contains("the agent resolution it stopped waiting for", StringComparison.Ordinal);

    private static Task<IActionResult> StartSend(
        ConversationsController controller,
        string threadId,
        string text = "hello"
    ) => StartSend(controller, threadId, new SendMessageRequest { Text = text });

    private static Task<IActionResult> StartSend(
        ConversationsController controller,
        string threadId,
        SendMessageRequest request
    ) => Task.Run(() => controller.SendMessage(threadId, request, CancellationToken.None));

    private static void AssertSandboxUnavailable(IActionResult result, string threadId)
    {
        var refused = Assert.IsType<ObjectResult>(result);
        refused.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        JsonSerializer
            .Serialize(refused.Value)
            .Should()
            .Contain("\"code\":\"sandbox_unavailable\"")
            .And.Contain(threadId);
    }

    private static Principal SignedIn(string userId) =>
        new()
        {
            TenantId = "tenant-a",
            Actor = new PrincipalRef(PrincipalKind.EndUser, userId),
            Source = PrincipalSource.Interactive,
        };

    /// <summary>
    /// An agent factory whose <paramref name="gatedBuild"/>-th build blocks until released, as a slow sandbox create
    /// does, and then returns, or throws <paramref name="gatedBuildFault"/>. Every other build returns at once.
    /// </summary>
    private sealed class GatedFactory(int gatedBuild = 1, Exception? gatedBuildFault = null)
    {
        private static readonly SandboxCredential Credential = new("owner", "key");
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<FakeMultiTurnAgent> _agents = new();
        private int _builds;

        public Task Entered => _entered.Task;

        public int Builds => Volatile.Read(ref _builds);

        /// <summary>Turns sent to every agent this factory built.</summary>
        public int Sends => _agents.Sum(agent => agent.SendCount);

        public void Release() => _release.TrySetResult();

        /// <param name="liveSessionId">
        /// When set, build N binds sandbox session <c>sess-N</c> and the registry reports this one as live, so a
        /// pooled agent bound to any other session is rebuilt before a turn.
        /// </param>
        /// <param name="probe">
        /// When set, build N binds sandbox session <c>sess-N</c> and the registry's liveness check is this probe.
        /// </param>
        /// <param name="providers">The pool's provider resolver; none when null.</param>
        public MultiTurnAgentPool CreatePool(
            string? liveSessionId = null,
            GatedLivenessProbe? probe = null,
            IProviderResolver? providers = null
        ) =>
            new(
                context =>
                {
                    var build = Interlocked.Increment(ref _builds);
                    if (build == gatedBuild)
                    {
                        _entered.TrySetResult();
                        // Bounded so a failing run frees its thread instead of pinning it for the rest of the suite.
                        _ = _release.Task.Wait(GateTimeout);
                        if (gatedBuildFault is not null)
                        {
                            throw gatedBuildFault;
                        }
                    }

                    var agent = new FakeMultiTurnAgent(context.ThreadId);
                    _agents.Enqueue(agent);
                    return new MultiTurnAgentPool.AgentCreationResult(agent)
                    {
                        StagedBinding =
                            liveSessionId is null && probe is null
                                ? null
                                : new SandboxEstablishedBinding(
                                    new WorkspaceRef("workspace-1"),
                                    Credential,
                                    Credential,
                                    $"sess-{build}"
                                ),
                    };
                },
                providers,
                conversationStore: null,
                NullLogger<MultiTurnAgentPool>.Instance,
                liveSessionResolver: probe is not null ? probe.ResolveAsync
                    : liveSessionId is null ? null
                    : (_, _) =>
                        Task.FromResult(new SandboxSession("workspace-1", liveSessionId, "workspace", "/workspace"))
            );
    }

    /// <summary>
    /// The registry's liveness check of a pooled agent's session. The probe blocks until released and takes no token,
    /// as a stuck gateway call does, then finds the session evicted. The registry recreates an evicted session only
    /// for a caller still waiting (it stops at a cancelled token before the create), and counts each recreate here.
    /// </summary>
    private sealed class GatedLivenessProbe
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _creates;

        public Task Entered => _entered.Task;

        /// <summary>Sessions recreated after a probe found theirs evicted.</summary>
        public int Creates => Volatile.Read(ref _creates);

        public void Release() => _release.TrySetResult();

        public async Task<SandboxSession> ResolveAsync(SandboxEstablishedBinding binding, CancellationToken ct)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(GateTimeout);
            ct.ThrowIfCancellationRequested();
            var created = Interlocked.Increment(ref _creates);
            return new SandboxSession("workspace-1", $"recreated-{created}", "workspace", "/workspace");
        }
    }

    /// <summary>
    /// A pool provider resolver where every provider is available, which records the thread of each availability
    /// check and the process's monitor contention count at that moment. The pool makes one check per agent lookup,
    /// just before it takes the per-thread lock. Lock-free, so the record itself contends for no monitor.
    /// </summary>
    private sealed class CallerRecordingProviders : IProviderResolver
    {
        private readonly TaskCompletionSource<AvailabilityCheck>[] _checks =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(_ => new TaskCompletionSource<AvailabilityCheck>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                )),
        ];
        private int _count;

        public string DefaultProviderId => "test";

        public bool IsKnown(string providerId) => true;

        public bool IsAvailable(string providerId)
        {
            var check = Interlocked.Increment(ref _count);
            var contention = Monitor.LockContentionCount;
            if (check <= _checks.Length)
            {
                _ = _checks[check - 1].TrySetResult(new AvailabilityCheck(Thread.CurrentThread, contention));
            }

            return true;
        }

        /// <summary>The <paramref name="check"/>-th availability check, once it has been made.</summary>
        public Task<AvailabilityCheck> CheckAsync(int check) => _checks[check - 1].Task.WaitAsync(SafetyTimeout);
    }

    /// <summary>The thread that made an availability check, and the process's monitor contention count then.</summary>
    private sealed record AvailabilityCheck(Thread Caller, long ContentionCount);

    /// <summary>An env reconcile that blocks until released and takes no token, as a stuck gateway call does.</summary>
    private sealed class GatedEnvApplier : NoOpSandboxEnvApplier
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public override async Task ApplyForActivationAsync(string threadId, CancellationToken ct)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(GateTimeout);
        }
    }

    /// <summary>A <see cref="FakeTimeProvider"/> that also hands the test each timer's due time, in arming order.</summary>
    private sealed class RecordingTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider _clock = new();
        private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();

        public override TimeZoneInfo LocalTimeZone => _clock.LocalTimeZone;

        public override long TimestampFrequency => _clock.TimestampFrequency;

        /// <summary>The due time of the next timer armed. A send arms its deadline before it starts to wait.</summary>
        public Task<TimeSpan> NextArmedAsync() => _armed.Reader.ReadAsync().AsTask().WaitAsync(SafetyTimeout);

        public void Advance(TimeSpan delta) => _clock.Advance(delta);

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        public override long GetTimestamp() => _clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            _ = _armed.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    private sealed record LoggedLine(LogLevel Level, string Message, Exception? Exception);

    /// <summary>Records every line the controller logs, and lets a test wait for the ones it expects.</summary>
    private sealed class RecordingLogger : ILogger<ConversationsController>
    {
        private readonly List<LoggedLine> _lines = [];
        private readonly List<(Func<LoggedLine, bool> Match, int Count, TaskCompletionSource Reached)> _waiters = [];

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
            List<TaskCompletionSource> reached = [];
            lock (_lines)
            {
                _lines.Add(new LoggedLine(logLevel, formatter(state, exception), exception));
                foreach (var waiter in _waiters.Where(w => _lines.Count(w.Match) >= w.Count).ToList())
                {
                    reached.Add(waiter.Reached);
                    _ = _waiters.Remove(waiter);
                }
            }

            reached.ForEach(r => r.TrySetResult());
        }

        /// <summary>Every line logged so far.</summary>
        public LoggedLine[] Snapshot()
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }

        /// <summary>The matching lines, once at least <paramref name="count"/> have been logged.</summary>
        public async Task<LoggedLine[]> WaitForAsync(Func<LoggedLine, bool> match, int count = 1)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lines)
            {
                if (_lines.Count(match) >= count)
                {
                    return [.. _lines.Where(match)];
                }

                _waiters.Add((match, count, reached));
            }

            await reached.Task.WaitAsync(SafetyTimeout);
            lock (_lines)
            {
                return [.. _lines.Where(match)];
            }
        }
    }

    private static ConversationsController CreateController(
        InMemoryConversationStore store,
        MultiTurnAgentPool pool,
        TimeProvider timeProvider,
        ILogger<ConversationsController>? logger = null,
        Principal? principal = null,
        SandboxEnvApplier? envApplier = null
    )
    {
        var modeStore = new Mock<IChatModeStore>();
        _ = modeStore
            .Setup(m => m.GetModeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string modeId, CancellationToken _) => SystemChatModes.GetById(modeId));

        return new ConversationsController(
            store,
            pool,
            modeStore.Object,
            Mock.Of<IWorkspaceStore>(),
            new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal(),
            new ConversationStatusResolver(store, store),
            timeProvider,
            new WorkflowRunRegistry(),
            TestAuthorizers.Disabled(principal),
            logger ?? NullLogger<ConversationsController>.Instance,
            NullLogger<AgentHierarchyService>.Instance,
            new SubAgentScanCoverageCache(),
            new ConversationDescendantScanner(store, NullLogger<ConversationDescendantScanner>.Instance),
            envApplier: envApplier
        );
    }

    private static Task SeedThreadMetadataForDefaultModeAsync(InMemoryConversationStore store, string threadId) =>
        store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );
}
