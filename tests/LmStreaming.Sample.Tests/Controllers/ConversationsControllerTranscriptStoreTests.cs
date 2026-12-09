using System.Collections.Immutable;
using LmStreaming.Sample.Tests.TestDoubles;
using Microsoft.Extensions.Time.Testing;

namespace LmStreaming.Sample.Tests.Controllers;

/// <summary>
/// What <c>POST /conversations/{id}/messages</c> answers while the conversation's agent refuses new input
/// because its store is not saving the transcript (#1038), and what a repeat of an idempotent send is told while
/// the first one's admission is still unsettled.
/// </summary>
public class ConversationsControllerTranscriptStoreTests
{
    [Fact]
    public async Task SendMessage_Returns503WithItsOwnCode_AndAnIdempotentRetryIsTakenOnceTheStoreCatchesUp()
    {
        // A bare throw would be a 500, "something broke", for a request that succeeds once the store has caught
        // up. Its own code tells a client this is neither queue_full nor agent_replaced: retrying at once will
        // not help. The admission is released, so the same idempotency key is taken afterwards rather than
        // reconciled to a turn that never ran.
        const string ThreadId = "thread-send-store-behind";
        var store = new InMemoryConversationStore();
        await using var pool = new MultiTurnAgentPool(
            (threadId, _, _) => new MultiTurnAgentPool.AgentCreationResult(new BackloggedAgent(threadId)),
            NullLogger<MultiTurnAgentPool>.Instance
        );
        var agent = (BackloggedAgent)
            pool.GetOrCreateAgent(ThreadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
        await store.SaveMetadataAsync(
            ThreadId,
            new ThreadMetadata
            {
                ThreadId = ThreadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );
        var controller = ConversationsControllerTests.CreateController(
            store,
            pool,
            ConversationsControllerTests.ModeStoreResolvingSystemModes()
        );
        var request = new SendMessageRequest { Text = "hello", IdempotencyKey = "retry-me" };

        var refused = await controller.SendMessage(ThreadId, request, CancellationToken.None);

        var obj = Assert.IsType<ObjectResult>(refused);
        obj.StatusCode.Should().Be(503);
        var body = JsonSerializer.Serialize(obj.Value);
        body.Should().Contain("\"code\":\"transcript_store_unresponsive\"");
        body.Should().Contain(ThreadId);
        agent.SendCount.Should().Be(0, "nothing was queued");

        agent.Backlogged = false;
        var retried = await controller.SendMessage(ThreadId, request, CancellationToken.None);

        Assert.IsType<AcceptedResult>(retried);
        agent.SendCount.Should().Be(1, "the retry reached the agent instead of reconciling to the refused send");
    }

    [Fact]
    public async Task A_duplicate_that_arrives_while_the_first_send_is_refused_is_not_told_it_was_accepted()
    {
        // The first send holds the key's admission while its agent refuses it, then gives the admission back. A
        // duplicate arriving in between found that record still pending and was answered 202 (queued: false), so
        // its caller held an input id for a turn that never ran. No receipt exists yet, so it is told to retry.
        const string ThreadId = "thread-send-store-behind-duplicate";
        var store = new InMemoryConversationStore();
        await using var pool = new MultiTurnAgentPool(
            (threadId, _, _) => new MultiTurnAgentPool.AgentCreationResult(new BackloggedAgent(threadId)),
            NullLogger<MultiTurnAgentPool>.Instance
        );
        var agent = (BackloggedAgent)
            pool.GetOrCreateAgent(ThreadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
        await store.SaveMetadataAsync(
            ThreadId,
            new ThreadMetadata
            {
                ThreadId = ThreadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );
        ConversationsController Controller() =>
            ConversationsControllerTests.CreateController(
                store,
                pool,
                ConversationsControllerTests.ModeStoreResolvingSystemModes()
            );
        var request = new SendMessageRequest { Text = "hello", IdempotencyKey = "sent-twice" };
        agent.SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Controller().SendMessage(ThreadId, request, CancellationToken.None);
        await agent.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var duplicate = await Controller().SendMessage(ThreadId, request, CancellationToken.None);

        var pending = duplicate.Should().BeAssignableTo<ObjectResult>().Subject;
        pending.StatusCode.Should().Be(503, "no receipt says the input was queued, and it never will be");
        JsonSerializer.Serialize(pending.Value).Should().Contain("\"code\":\"admission_pending\"");

        agent.SendGate.SetResult();
        var refused = (await first).Should().BeAssignableTo<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(503);
        JsonSerializer.Serialize(refused.Value).Should().Contain("\"code\":\"transcript_store_unresponsive\"");
        agent.SendCount.Should().Be(0, "neither send queued anything");
    }

    [Fact]
    public async Task A_duplicate_that_finds_only_the_first_sends_provisional_marker_is_not_told_it_was_accepted()
    {
        // The agent records an input as accepted just before it enqueues it, and withdraws the record when its queue
        // is full. A duplicate arriving in between read that record as input not started yet and was answered 202
        // (queued: false) for input that never queues. While the admission is that young, a bare record proves
        // nothing, so the duplicate is told to retry.
        const string ThreadId = "thread-send-provisional-marker";
        var store = new InMemoryConversationStore();
        await using var pool = new MultiTurnAgentPool(
            (threadId, _, _) => new MultiTurnAgentPool.AgentCreationResult(new QueueFullAgent(threadId, store)),
            NullLogger<MultiTurnAgentPool>.Instance
        );
        var agent = (QueueFullAgent)
            pool.GetOrCreateAgent(ThreadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
        await SeedDefaultModeAsync(store, ThreadId);
        ConversationsController Controller() =>
            ConversationsControllerTests.CreateController(
                store,
                pool,
                ConversationsControllerTests.ModeStoreResolvingSystemModes()
            );
        var request = new SendMessageRequest { Text = "hello", IdempotencyKey = "sent-twice" };
        agent.SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Controller().SendMessage(ThreadId, request, CancellationToken.None);
        await agent.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        (await store.ListAcceptedInputIdsAsync(ThreadId)).Should().ContainSingle("the first send's record is in place");
        var duplicate = await Controller().SendMessage(ThreadId, request, CancellationToken.None);

        var pending = duplicate.Should().BeAssignableTo<ObjectResult>().Subject;
        pending.StatusCode.Should().Be(503, "only a record the queue may still refuse says the input was taken");
        JsonSerializer.Serialize(pending.Value).Should().Contain("\"code\":\"admission_pending\"");

        agent.SendGate.SetResult();
        var refused = (await first).Should().BeAssignableTo<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(503);
        JsonSerializer.Serialize(refused.Value).Should().Contain("\"code\":\"queue_full\"");
        (await store.ListAcceptedInputIdsAsync(ThreadId)).Should().BeEmpty("the refusal withdrew its record");
        agent.SendCount.Should().Be(0, "neither send queued anything");
    }

    [Fact]
    public async Task A_retry_that_loses_the_retake_of_a_stale_admission_is_not_told_it_was_accepted()
    {
        // An admission left pending past the grace, with no live input behind it, is re-taken under its own
        // reservation: a compare-and-set, so of several retries one wins. A retry that loses has queued nothing and
        // holds no receipt for the input, so it is told to retry, as within the grace, never 202.
        const string ThreadId = "thread-send-stale-admission";
        var store = new ReleaseLosingStore(new InMemoryConversationStore());
        await using var pool = new MultiTurnAgentPool(
            (threadId, _, _) =>
                new MultiTurnAgentPool.AgentCreationResult(
                    new FakeMultiTurnAgent(threadId) { RejectAsQueueFull = true }
                ),
            NullLogger<MultiTurnAgentPool>.Instance
        );
        var agent = (FakeMultiTurnAgent)
            pool.GetOrCreateAgent(ThreadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
        await SeedDefaultModeAsync(store, ThreadId);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var controller = ConversationsControllerTests.CreateController(
            store,
            pool,
            ConversationsControllerTests.ModeStoreResolvingSystemModes(),
            timeProvider: time
        );
        var request = new SendMessageRequest { Text = "hello", IdempotencyKey = "left-pending" };

        // The first send is refused, and so is the release of its admission, which stays pending: what a host
        // that died between admitting an input and queueing it leaves behind.
        var refused = (await controller.SendMessage(ThreadId, request, CancellationToken.None))
            .Should()
            .BeAssignableTo<ObjectResult>()
            .Subject;
        JsonSerializer.Serialize(refused.Value).Should().Contain("\"code\":\"queue_full\"");
        time.Advance(TimeSpan.FromMinutes(5));

        var retry = await controller.SendMessage(ThreadId, request, CancellationToken.None);

        store.ReleaseAttempts.Should().Be(2, "the retry found the admission stale and tried to re-take it");
        var pending = retry.Should().BeAssignableTo<ObjectResult>().Subject;
        pending.StatusCode.Should().Be(503, "the retry lost the re-take, so nothing says its input was queued");
        JsonSerializer.Serialize(pending.Value).Should().Contain("\"code\":\"admission_pending\"");
        agent.SendCount.Should().Be(0, "nothing was queued");
    }

    private static Task SeedDefaultModeAsync(IConversationStore store, string threadId) =>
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

    /// <summary>
    /// A pooled agent whose input queue is full, sending as <c>MultiTurnAgentBase.TrySendAsync</c> does: it records
    /// the input as accepted, finds the queue full, withdraws the record and returns null.
    /// <see cref="FakeMultiTurnAgent.SendGate"/> holds it between the record and the withdrawal.
    /// </summary>
    private sealed class QueueFullAgent(string threadId, IRunLedgerStore ledger)
        : FakeMultiTurnAgent(threadId),
            IMultiTurnAgent
    {
        async ValueTask<SendReceipt?> IMultiTurnAgent.TrySendAsync(
            List<IMessage> messages,
            string? inputId,
            string? parentRunId,
            CancellationToken ct
        )
        {
            var receiptId = inputId ?? Guid.NewGuid().ToString("N");
            await ledger.RecordAcceptedInputAsync(ThreadId, receiptId, DateTimeOffset.UtcNow, ct);
            if (SendGate is { } gate)
            {
                _ = SendEntered.TrySetResult();

                // A guard, never a sleep: the wait ends the moment the test opens the gate.
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }

            await ledger.RemoveAcceptedInputAsync(ThreadId, receiptId, ct);
            return null;
        }
    }

    /// <summary>
    /// An admission store that never retracts a record: every <see cref="TryReleaseAcceptanceAsync"/> answers
    /// false, as when another caller's compare-and-set got there first or the store could not get exclusive access
    /// in time. Everything else is the wrapped store's.
    /// </summary>
    private sealed class ReleaseLosingStore(InMemoryConversationStore inner) : IConversationStore, IInputAcceptanceStore
    {
        private int _releaseAttempts;

        public int ReleaseAttempts => Volatile.Read(ref _releaseAttempts);

        public Task<bool> TryReleaseAcceptanceAsync(
            string threadId,
            string inputId,
            Guid reservationId,
            CancellationToken ct = default
        )
        {
            _ = Interlocked.Increment(ref _releaseAttempts);
            return Task.FromResult(false);
        }

        public Task<InputAcceptance?> TryReserveAcceptanceAsync(
            InputAcceptance acceptance,
            CancellationToken ct = default
        ) => inner.TryReserveAcceptanceAsync(acceptance, ct);

        public Task<InputAcceptance?> GetAcceptanceAsync(
            string threadId,
            string inputId,
            CancellationToken ct = default
        ) => inner.GetAcceptanceAsync(threadId, inputId, ct);

        public Task<bool> TryRecordOutcomeAsync(InputAcceptance acceptance, CancellationToken ct = default) =>
            inner.TryRecordOutcomeAsync(acceptance, ct);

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

        public Task<IReadOnlyList<ThreadMetadata>> ListThreadsAsync(
            ConversationListScope scope,
            int limit = 50,
            int offset = 0,
            ConversationListOptions? options = null,
            CancellationToken ct = default
        ) => inner.ListThreadsAsync(scope, limit, offset, options, ct);
    }
}
