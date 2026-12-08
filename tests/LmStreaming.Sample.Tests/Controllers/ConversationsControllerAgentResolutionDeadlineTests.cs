using System.Collections.Immutable;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.Tests.Agents;
using LmStreaming.Sample.Tests.TestDoubles;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace LmStreaming.Sample.Tests.Controllers;

/// <summary>
/// A REST turn's wait for its agent is bounded by <see cref="ConversationsController.AgentResolutionBudget"/>, so a
/// cold build that outlasts it answers the 503 a caller retries on instead of outliving the caller's own timeout.
/// </summary>
/// <remarks>
/// The agent factory blocks on a gate the test holds, which is what a slow sandbox create looks like from the
/// controller: <c>GetOrCreateAgent</c> is synchronous and its factory takes no token. Time is a
/// <see cref="FakeTimeProvider"/>, so the budget expires when the test advances it, never on the wall clock. Each
/// send starts off the test thread because, without the deadline, it ran the factory on its caller and would block
/// the test instead of failing it.
/// </remarks>
public sealed class ConversationsControllerAgentResolutionDeadlineTests
{
    /// <summary>Real-time bound on every wait, so a regression fails the test instead of hanging the run.</summary>
    private static readonly TimeSpan SafetyTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SendMessage_answers_503_when_the_agent_outlasts_the_budget_and_the_retry_gets_the_same_build()
    {
        var store = new InMemoryConversationStore();
        const string threadId = "thread-slow-agent-build";
        await SeedThreadMetadataForDefaultModeAsync(store, threadId);
        var factory = new GatedFactory();
        await using var pool = factory.CreatePool();
        var time = new FakeTimeProvider();
        var controller = CreateController(store, pool, time);

        try
        {
            var firstSend = Task.Run(() =>
                controller.SendMessage(threadId, new SendMessageRequest { Text = "hello" }, CancellationToken.None)
            );
            await factory.Entered.WaitAsync(SafetyTimeout);

            time.Advance(ConversationsController.AgentResolutionBudget);

            var refused = Assert.IsType<ObjectResult>(await firstSend.WaitAsync(SafetyTimeout));
            refused.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
            var body = JsonSerializer.Serialize(refused.Value);
            body.Should().Contain("\"code\":\"sandbox_unavailable\"").And.Contain(threadId);
        }
        finally
        {
            factory.Release();
        }

        // The retry finds the build the first request stopped waiting for: it was not cancelled, and no second
        // build started.
        var retry = await controller
            .SendMessage(threadId, new SendMessageRequest { Text = "hello again" }, CancellationToken.None)
            .WaitAsync(SafetyTimeout);

        Assert.IsType<AcceptedResult>(retry);
        factory.Builds.Should().Be(1);
        pool.HasAgent(threadId).Should().BeTrue();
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

    /// <summary>An agent factory that blocks until released, as a slow sandbox create does.</summary>
    private sealed class GatedFactory
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _builds;

        public Task Entered => _entered.Task;

        public int Builds => Volatile.Read(ref _builds);

        public void Release() => _release.TrySetResult();

        public MultiTurnAgentPool CreatePool() =>
            new(
                context =>
                {
                    _ = Interlocked.Increment(ref _builds);
                    _entered.TrySetResult();
                    // Bounded so a failing run frees its thread instead of pinning it for the rest of the suite.
                    _ = _release.Task.Wait(SafetyTimeout);
                    return new MultiTurnAgentPool.AgentCreationResult(new FakeMultiTurnAgent(context.ThreadId));
                },
                providerRegistry: null,
                conversationStore: null,
                NullLogger<MultiTurnAgentPool>.Instance
            );
    }

    private static ConversationsController CreateController(
        InMemoryConversationStore store,
        MultiTurnAgentPool pool,
        TimeProvider timeProvider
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
            TestAuthorizers.Disabled(),
            NullLogger<ConversationsController>.Instance,
            NullLogger<AgentHierarchyService>.Instance,
            new SubAgentScanCoverageCache(),
            new ConversationDescendantScanner(store, NullLogger<ConversationDescendantScanner>.Instance)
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
