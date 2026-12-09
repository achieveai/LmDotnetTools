using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// What a release reports when the local cleanup after a confirmed DELETE fails, and what a cancelled workspace
/// release leaves behind on a slot still being created. Each release here deletes the dedicated sandboxes of one
/// owner, so every cleanup drops its sandbox's record from a store this suite controls.
/// </summary>
/// <remarks>
/// A cleanup swallows its own store and secret failures, so the only fault that escapes one is a throw from where
/// it reports them: the logger. This suite's logger throws when a record drop reports its failure, which makes that
/// cleanup fault the way an unexpected throw anywhere in it would.
/// </remarks>
public class SandboxSessionRegistryReleaseCleanupTests
{
    private const string Owner = "thread-a";
    private const string DefaultAppId = "default-app";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private const string RecordDropTemplate =
        "Failed to drop sandbox session {SessionId} from the records of owner {OwnerThreadId}";

    [Fact]
    public async Task A_release_whose_two_cleanups_fail_throws_the_first_and_logs_the_second_with_its_session()
    {
        var (registry, gateway, logger) = CreateRegistry();
        await using var scope = registry;
        _ = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-1", OwnerThreadId: Owner));
        _ = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-2", OwnerThreadId: Owner));

        var release = () => registry.ReleaseOwnedSessionsAsync(Owner);

        var thrown = (await release.Should().ThrowAsync<InvalidOperationException>()).Which;
        gateway.DeletedSessionIds.Should().HaveCount(2, "both sandboxes are deleted before either cleanup is joined");
        var (first, second) = (gateway.DeletedSessionIds[0], gateway.DeletedSessionIds[1]);
        thrown.Should().BeSameAs(logger.FaultFor(first), "a release that completed reports its first cleanup fault");
        logger
            .CleanupFaultLines()
            .Should()
            .Equal(
                [(second, logger.FaultFor(second))],
                "the second fault is logged once, naming its own session, so it is not lost behind the first"
            );
    }

    [Fact]
    public async Task A_release_ended_by_a_delete_fault_throws_that_fault_and_logs_both_failed_cleanups()
    {
        var (registry, gateway, logger) = CreateRegistry();
        await using var scope = registry;
        _ = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-1", OwnerThreadId: Owner));
        _ = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-2", OwnerThreadId: Owner));
        // The third sandbox is still being created when the release starts, so the release deletes the other two
        // first, whatever order it holds them in, and only then sends the DELETE that faults.
        var createGate = gateway.HoldCreates();
        var creating = registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-3", OwnerThreadId: Owner));
        await gateway.WaitForHeldCreateAsync();
        var deleteFault = new InvalidOperationException("The DELETE broke inside the transport.");
        gateway.FaultDeleteOf("sess-3", deleteFault);

        var release = registry.ReleaseOwnedSessionsAsync(Owner);
        await gateway.WaitForDeletesAsync(2);
        createGate.SetResult();
        _ = await creating;

        var thrown = (await ((Func<Task>)(() => release)).Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Should().BeSameAs(deleteFault, "the exception already leaving is the one the caller sees");
        var (first, second) = (gateway.DeletedSessionIds[0], gateway.DeletedSessionIds[1]);
        logger
            .CleanupFaultLines()
            .Should()
            .BeEquivalentTo(
                [(first, logger.FaultFor(first)), (second, logger.FaultFor(second))],
                "every cleanup fault is logged with its session when another exception ends the release"
            );
    }

    [Fact]
    public async Task Cancelled_workspace_releases_leave_nothing_waiting_on_a_slot_still_being_created()
    {
        var (registry, gateway, _) = CreateRegistry(failCleanups: false);
        await using var scope = registry;
        var deleted = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-0", OwnerThreadId: Owner));
        // A first release, parked in its DELETE, holds back the owner's second one, which takes the slot below out
        // of use but cannot wait on it yet: the slot's only waiters are its creator and the workspace releases.
        var deleteGate = gateway.HoldDeletes();
        var parked = registry.ReleaseOwnedSessionsAsync(Owner);
        await gateway.WaitForDeletesAsync(1);
        var createGate = gateway.HoldCreates();
        var creating = registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-1", OwnerThreadId: Owner));
        await gateway.WaitForHeldCreateAsync();
        var queued = registry.ReleaseOwnedSessionsAsync(Owner);
        var slot = registry.RetiringSlotTasksForTest(Owner).Should().ContainSingle(task => !task.IsCompleted).Subject;
        var waitingBefore = ContinuationCount(slot);

        var waitingAfterEachCancel = new List<int>();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var cancel = new CancellationTokenSource();
            var waitingBeforeThisRelease = ContinuationCount(slot);
            var release = registry.ReleaseWorkspaceSessionsAsync("ws-1", DefaultAppId, cancel.Token);
            ContinuationCount(slot)
                .Should()
                .Be(waitingBeforeThisRelease + 1, "the release waits on the slot still being created");
            await cancel.CancelAsync();
            await ((Func<Task>)(() => release)).Should().ThrowAsync<OperationCanceledException>();
            waitingAfterEachCancel.Add(ContinuationCount(slot));
        }

        waitingAfterEachCancel
            .Should()
            .Equal(
                Enumerable.Repeat(waitingBefore, 5),
                "a cancelled release must not stay attached to a slot that may never resolve"
            );
        deleteGate.SetResult();
        createGate.SetResult();
        var created = await creating;
        await parked;
        await queued;
        gateway.DeletedSessionIds.Should().Equal(deleted.SessionId, created.SessionId);
        registry
            .RetiringSlotCountForTest(Owner)
            .Should()
            .Be(0, "the release left waiting deletes the slot once it resolves");
    }

    [Fact]
    public async Task A_release_whose_wait_ended_on_one_slot_leaves_nothing_waiting_on_the_other()
    {
        var (registry, gateway, _) = CreateRegistry(failCleanups: false);
        await using var scope = registry;
        var earlier = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-0", OwnerThreadId: Owner));
        // An earlier release, parked in its DELETE, holds this one back until both slots below are counted.
        var earlierDeleteGate = gateway.HoldDeletes();
        var parked = registry.ReleaseOwnedSessionsAsync(Owner);
        await gateway.WaitForDeletesAsync(1);
        // Each create waits on the gate set before it arrived, so the two resolve one at a time.
        var firstGate = gateway.HoldCreates();
        var first = registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-1", OwnerThreadId: Owner));
        await gateway.WaitForHeldCreateAsync();
        var secondGate = gateway.HoldCreates();
        var second = registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-2", OwnerThreadId: Owner));
        await gateway.WaitForHeldCreateAsync();
        var release = registry.ReleaseOwnedSessionsAsync(Owner);
        var slots = registry.RetiringSlotTasksForTest(Owner).Where(task => !task.IsCompleted).ToList();
        slots.Should().HaveCount(2);
        var creatorsOnly = slots.Select(ContinuationCount).ToList();
        var deleteGate = gateway.HoldDeletes();
        earlierDeleteGate.SetResult();
        await parked;
        // The release then waits on both on the thread pool; nothing it does says so but the slots themselves.
        SpinWait
            .SpinUntil(() => slots.Select(ContinuationCount).SequenceEqual(creatorsOnly.Select(c => c + 1)), Patience)
            .Should()
            .BeTrue("the release waits on both slots still being created");

        firstGate.SetResult();
        var deleted = await first;
        await gateway.WaitForDeletesAsync(1);

        // Parked in the first one's DELETE: its wait on both slots is over.
        var stillCreating = slots.FindIndex(task => !task.IsCompleted);
        ContinuationCount(slots[stillCreating])
            .Should()
            .Be(creatorsOnly[stillCreating], "a wait that ended leaves nothing behind on the slot still being created");
        deleteGate.SetResult();
        secondGate.SetResult();
        var created = await second;
        await release;
        gateway.DeletedSessionIds.Should().Equal(earlier.SessionId, deleted.SessionId, created.SessionId);
    }

    /// <summary>
    /// The continuations still registered on <paramref name="task"/>: each is kept alive, with whatever it captured,
    /// until the task completes. Read from the runtime's own field, which holds one continuation, or a list of them
    /// in which a removed one leaves a null.
    /// </summary>
    private static int ContinuationCount(Task task)
    {
        task.IsCompleted.Should().BeFalse("a completed task has run its continuations and holds none");
        var field = typeof(Task).GetField("m_continuationObject", BindingFlags.NonPublic | BindingFlags.Instance);
        field.Should().NotBeNull("the runtime keeps a task's continuations in m_continuationObject");
        switch (field!.GetValue(task))
        {
            case null:
                return 0;
            case List<object?> list:
                lock (list)
                {
                    return list.Count(continuation => continuation is not null);
                }
            default:
                return 1;
        }
    }

    private static (SandboxSessionRegistry Registry, Gateway Gateway, CleanupFaultingLogger Logger) CreateRegistry(
        bool failCleanups = true
    )
    {
        var gateway = new Gateway();
        var logger = new CleanupFaultingLogger();
        var options = new SandboxGatewayOptions { BaseUrl = "http://localhost:3000", AppId = DefaultAppId };
        var registry = new SandboxSessionRegistry(
            new SandboxGatewayLifetime(
                options,
                NullLogger<SandboxGatewayLifetime>.Instance,
                new HttpClient(new Gateway())
            ),
            options,
            logger,
            new HttpClient(gateway),
            new AuthOptions(),
            new SessionSecretStore(
                Path.Combine(Path.GetTempPath(), "lmstreaming-test-secrets", Guid.NewGuid().ToString("N")),
                NullLogger<SessionSecretStore>.Instance
            ),
            ownedSandboxes: new RemovalFailingOwnedStore(failCleanups)
        );
        return (registry, gateway, logger);
    }

    /// <summary>Owned-sandbox records in memory: a create's record is written, and with
    /// <paramref name="failRemovals"/> every removal of one fails.</summary>
    private sealed class RemovalFailingOwnedStore(bool failRemovals) : IOwnedSandboxStore
    {
        private readonly Dictionary<string, IReadOnlyList<OwnedSandboxRecord>> _records = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<OwnedSandboxRecord>> LoadAsync(string threadId, CancellationToken ct = default)
        {
            lock (_records)
            {
                return Task.FromResult(_records.GetValueOrDefault(threadId) ?? []);
            }
        }

        public Task UpdateAsync(
            string threadId,
            Func<IReadOnlyList<OwnedSandboxRecord>, IReadOnlyList<OwnedSandboxRecord>> update,
            CancellationToken ct = default
        )
        {
            lock (_records)
            {
                var current = _records.GetValueOrDefault(threadId) ?? [];
                var next = update(current);
                if (failRemovals && next.Count < current.Count)
                {
                    return Task.FromException(new IOException("The sandbox record store failed."));
                }

                _records[threadId] = next;
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>
    /// Records every line, and throws a fault of its own, once per session, when a record drop reports its failure.
    /// </summary>
    private sealed class CleanupFaultingLogger : ILogger<SandboxSessionRegistry>
    {
        private readonly object _gate = new();
        private readonly List<(string? Template, string? SessionId, Exception? Exception)> _lines = [];
        private readonly Dictionary<string, Exception> _faults = new(StringComparer.Ordinal);

        /// <summary>The fault the cleanup of <paramref name="sessionId"/> threw.</summary>
        public Exception FaultFor(string sessionId)
        {
            lock (_gate)
            {
                return _faults[sessionId];
            }
        }

        /// <summary>Every line that carried one of the cleanup faults, other than the throw itself.</summary>
        public IReadOnlyList<(string? SessionId, Exception? Fault)> CleanupFaultLines()
        {
            lock (_gate)
            {
                return
                [
                    .. _lines
                        .Where(line => line.Exception is not null && _faults.ContainsValue(line.Exception))
                        .Select(line => (line.SessionId, line.Exception)),
                ];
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
            var properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            var template = properties.FirstOrDefault(property => property.Key == "{OriginalFormat}").Value as string;
            var sessionId = properties.FirstOrDefault(property => property.Key == "SessionId").Value as string;
            lock (_gate)
            {
                if (template == RecordDropTemplate && sessionId is not null && !_faults.ContainsKey(sessionId))
                {
                    var fault = new InvalidOperationException($"Simulated cleanup fault for {sessionId}");
                    _faults[sessionId] = fault;
                    throw fault;
                }

                _lines.Add((template, sessionId, exception));
            }
        }
    }

    /// <summary>
    /// An in-memory gateway: creates numbered <c>sess-1</c>, <c>sess-2</c>, ... in arrival order, DELETEs recorded,
    /// and the holds and the fault these cases need. Anything else (the health probe) answers 200.
    /// </summary>
    private sealed class Gateway : HttpMessageHandler
    {
        private static readonly TimeSpan S_patience = TimeSpan.FromSeconds(10);

        private readonly object _gate = new();
        private readonly List<string> _deleted = [];
        private readonly SemaphoreSlim _createsHeld = new(0);
        private readonly SemaphoreSlim _deletesArrived = new(0);
        private TaskCompletionSource? _createHold;
        private TaskCompletionSource? _deleteHold;
        private (string SessionId, Exception Fault)? _deleteFault;
        private int _creates;

        /// <summary>The sandboxes the gateway deleted, in order.</summary>
        public IReadOnlyList<string> DeletedSessionIds
        {
            get
            {
                lock (_gate)
                {
                    return [.. _deleted];
                }
            }
        }

        /// <summary>Holds every create from now on until the returned gate opens.</summary>
        public TaskCompletionSource HoldCreates()
        {
            var gate = NewGate();
            Volatile.Write(ref _createHold, gate);
            return gate;
        }

        /// <summary>Holds every DELETE from now on, after it arrived, until the returned gate opens.</summary>
        public TaskCompletionSource HoldDeletes()
        {
            var gate = NewGate();
            Volatile.Write(ref _deleteHold, gate);
            return gate;
        }

        /// <summary>The next DELETE of <paramref name="sessionId"/> throws <paramref name="fault"/> from the transport:
        /// no gateway answer, so not a refusal the release keeps for a retry.</summary>
        public void FaultDeleteOf(string sessionId, Exception fault)
        {
            lock (_gate)
            {
                _deleteFault = (sessionId, fault);
            }
        }

        public Task WaitForHeldCreateAsync() => WaitForAsync(_createsHeld, 1, "held create");

        public Task WaitForDeletesAsync(int count) => WaitForAsync(_deletesArrived, count, "DELETE");

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/sandboxes", StringComparison.Ordinal))
            {
                var sessionId = $"sess-{Interlocked.Increment(ref _creates)}";
                if (Volatile.Read(ref _createHold) is { } hold)
                {
                    _ = _createsHeld.Release();
                    await hold.Task.WaitAsync(cancellationToken);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""
                        { "session_id": "{{sessionId}}", "container_id": "c-{{sessionId}}",
                          "volumes": { "workspace": { "container_path": "/workspace", "read_only": false } } }
                        """,
                        Encoding.UTF8,
                        "application/json"
                    ),
                };
            }

            if (request.Method == HttpMethod.Delete && path.Contains("/sandboxes/", StringComparison.Ordinal))
            {
                var sessionId = path[(path.LastIndexOf('/') + 1)..];
                _ = _deletesArrived.Release();
                if (Volatile.Read(ref _deleteHold) is { } hold)
                {
                    await hold.Task.WaitAsync(cancellationToken);
                }

                lock (_gate)
                {
                    if (_deleteFault is { } fault && fault.SessionId == sessionId)
                    {
                        _deleteFault = null;
                        throw fault.Fault;
                    }

                    _deleted.Add(sessionId);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static async Task WaitForAsync(SemaphoreSlim arrivals, int count, string what)
        {
            for (var seen = 0; seen < count; seen++)
            {
                if (!await arrivals.WaitAsync(S_patience))
                {
                    throw new TimeoutException($"Only {seen} of {count} expected {what}s reached the gateway.");
                }
            }
        }
    }
}
