using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmCore.Utils;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.UsageAccounting;
using LmStreaming.Sample.Models;

namespace LmStreaming.Sample.Persistence;

/// <summary>
/// The sample's shared store with a durable, relation-only child index. Metadata remains authoritative;
/// every host instance rebuilds before admitting mutations or hierarchy reads, so a crashed publication
/// can never make an old sidecar certify completeness. All writers must use this instance.
/// </summary>
public sealed class IndexedConversationStore(
    IConversationStore inner,
    string indexPath,
    TimeProvider? timeProvider = null
)
    : IConversationStore,
        IConversationThreadIdLookupStore,
        IConversationOwnershipStore,
        IConversationUsageStore,
        IRunLedgerStore,
        IRunLifecycleStore,
        IInputAcceptanceStore,
        IConversationListingStore,
        IConversationRelationStore
{
    private readonly SemaphoreSlim _initialize = new(1, 1);
    private readonly SemaphoreSlim _publish = new(1, 1);
    private static readonly StringComparer StorageComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static int s_relationFallbackWarningLogged;
    private static int s_ownershipFallbackWarningLogged;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _mutationGates = new(StorageComparer);
    private readonly object _gate = new();
    private Dictionary<string, string> _parents = new(StringComparer.Ordinal);
    private Dictionary<string, HashSet<string>> _children = new(StringComparer.Ordinal);

    // The ids in _parents under each storage key, so a write is judged and relinked without a scan.
    // After startup all three maps change in place, only while holding both _publish and _gate.
    private Dictionary<string, HashSet<string>> _idsByKey = new(StorageComparer);
    private bool _ready;
    private long _epoch;
    private int _pending;
    private bool _faulted;

    // While faulted, a read reruns the startup rebuild at most once per interval: a failure such as a briefly
    // full disk is usually transient, and without this the host refused every hierarchy read until restart.
    internal static readonly TimeSpan FaultRepairInterval = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private DateTimeOffset _nextRepairAt;

    public sealed class HierarchyBusyException()
        : InvalidOperationException("Hierarchy metadata is changing; retry discovery.")
    {
        public string Reason { get; init; } = "unspecified";
        public int PendingCount { get; init; }
        public int Attempts { get; init; }
        public long SnapshotEpoch { get; init; }
        public long CurrentEpoch { get; init; }
    }

    private T Capability<T>() =>
        inner is T capability
            ? capability
            : throw new NotSupportedException($"The wrapped store does not implement {typeof(T).Name}.");

    /// <summary>One complete startup backfill; a disk snapshot is derived state, not readiness proof.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initialize.WaitAsync(ct);
        try
        {
            if (_ready)
                return;
            var parents = await LoadParentsAsync(ct);
            await PersistAsync(parents, ct);
            lock (_gate)
            {
                _parents = parents;
                RebuildDerived();
                _ready = true;
                _epoch++;
            }
        }
        finally
        {
            _initialize.Release();
        }
    }

    // Every parent link, read from authoritative metadata.
    private async Task<Dictionary<string, string>> LoadParentsAsync(CancellationToken ct)
    {
        if (inner is IConversationRelationStore relations)
        {
            var links = await relations.ListSubAgentParentLinksAsync(ct);
            return links.ToDictionary(link => link.ThreadId, link => link.ParentThreadId, StringComparer.Ordinal);
        }
        WarnFallbackOnce(
            ref s_relationFallbackWarningLogged,
            "hierarchy initialization",
            nameof(IConversationRelationStore)
        );
        var metadata = await inner.ListThreadsAsync(int.MaxValue, 0, ct: ct);
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in metadata)
        {
            if (SubAgentProvenance.TryProject(row) is { ParentThreadId: { } parent })
                parents.Add(row.ThreadId, parent);
        }
        return parents;
    }

    // Reruns the startup rebuild for a faulted index, at most once per FaultRepairInterval. Holding _publish
    // keeps every reconcile out, so no new fault can land mid-rebuild; writes judged while faulted are always
    // marked, so one that lands after the listing still reconciles after it. Only a complete rebuild and
    // write clears the fault; a failed one leaves reads refusing exactly as before.
    private async Task RepairIfDueAsync(CancellationToken ct)
    {
        if (!RepairDue(out _))
            return;
        await _publish.WaitAsync(ct);
        try
        {
            // Reserve the attempt only once the gate is held: a waiter canceled in the queue spends nothing,
            // and one that queued behind a rebuild finds the fault cleared or the next attempt not yet due.
            DateTimeOffset reserved;
            lock (_gate)
            {
                if (!RepairDue(out var now))
                {
                    // Canceled since the gate was granted: say so, not the fault the caller would read next.
                    ct.ThrowIfCancellationRequested();
                    return;
                }
                reserved = _nextRepairAt;
                _nextRepairAt = now + FaultRepairInterval;
            }
            try
            {
                var parents = await LoadParentsAsync(ct);
                await PersistAsync(parents, ct);
                lock (_gate)
                {
                    _parents = parents;
                    RebuildDerived();
                    _faulted = false;
                    _epoch++;
                }
                Trace.TraceInformation("Hierarchy index rebuilt from metadata after a publication failure");
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // The caller gave up, and hears that even if the write failed before it looked at the token.
                // Hand the attempt back to the next read, which reports a failure that lasts.
                lock (_gate)
                    _nextRepairAt = reserved;
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                Trace.TraceError(
                    "Hierarchy index rebuild failed; discovery stays refused until the next attempt: {0}",
                    ex
                );
            }
        }
        finally
        {
            _publish.Release();
        }
    }

    private bool RepairDue(out DateTimeOffset now)
    {
        now = _time.GetUtcNow();
        lock (_gate)
            return _faulted && now >= _nextRepairAt;
    }

    private Task PersistAsync(Dictionary<string, string> parents, CancellationToken ct) =>
        AtomicFile.WriteJsonAsync(indexPath, new { schemaVersion = 1, parents }, new JsonSerializerOptions(), ct);

    private void WarnFallbackOnce(ref int warningLogged, string operation, string capability)
    {
        if (Interlocked.Exchange(ref warningLogged, 1) == 0)
        {
            Trace.TraceWarning(
                "Conversation store {0} does not implement {1}; {2} is falling back to full conversation listing",
                inner.GetType().Name,
                capability,
                operation
            );
        }
    }

    private void RebuildDerived()
    {
        _children = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        _idsByKey = new Dictionary<string, HashSet<string>>(StorageComparer);
        foreach (var (child, parent) in _parents)
        {
            Add(_children, parent, child);
            Add(_idsByKey, StorageKey(child), child);
        }
    }

    private static void Add(Dictionary<string, HashSet<string>> sets, string key, string id)
    {
        if (!sets.TryGetValue(key, out var set))
            sets[key] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(id);
    }

    private static void Remove(Dictionary<string, HashSet<string>> sets, string key, string id)
    {
        if (sets.TryGetValue(key, out var set) && set.Remove(id) && set.Count == 0)
            sets.Remove(key);
    }

    private static string? ParentOf(ThreadMetadata? metadata) =>
        metadata is null ? null : SubAgentProvenance.TryProject(metadata)?.ParentThreadId;

    // Whether a storage slot's published link already says what its record says: no entry for a root, or
    // exactly this child under the same parent. Callers hold _gate.
    private bool LinkMatches(string key, string childId, string? parent)
    {
        var ids = _idsByKey.GetValueOrDefault(key);
        return parent is null
            ? ids is null
            : ids is { Count: 1 }
                && ids.Contains(childId)
                && _parents.TryGetValue(childId, out var current)
                && current == parent;
    }

    // Points a storage slot at its record's link: drops every alias under the slot, then links the child.
    // Callers hold _publish and _gate.
    private void Relink(string key, string childId, string? parent)
    {
        foreach (var alias in _idsByKey.GetValueOrDefault(key)?.ToArray() ?? [])
            Unlink(alias);
        if (parent is null)
            return;
        Unlink(childId);
        _parents[childId] = parent;
        Add(_children, parent, childId);
        Add(_idsByKey, StorageKey(childId), childId);
    }

    private void Unlink(string childId)
    {
        if (!_parents.Remove(childId, out var parent))
            return;
        Remove(_children, parent, childId);
        Remove(_idsByKey, StorageKey(childId), childId);
    }

    private static string StorageKey(string threadId) =>
        Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(string.Join("_", threadId.Split(Path.GetInvalidFileNameChars())))
        );

    // `mutate` must call its argument with the record it is about to store (null for a delete), before
    // the write can land.
    private async Task MutateAsync(string threadId, Func<Action<ThreadMetadata?>, Task> mutate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(threadId);
        await InitializeAsync(ct);
        // Use the file store's sanitization identity so aliases cannot reorder reconciliation.
        var key = StorageKey(threadId);
        var mutationGate = _mutationGates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await mutationGate.WaitAsync(ct);
        var marked = false;

        // Only a write that changes this slot's parent link is a hierarchy change, and it holds reads off
        // until it is published. Usage, context, status and tenant writes leave every link as it is, so
        // reads go on. The slot's mutation gate keeps its link still between the check and the write.
        void Mark(ThreadMetadata? next)
        {
            var parent = ParentOf(next);
            lock (_gate)
            {
                // A record naming another thread may read back under either id: always reconcile it. So is
                // every write while faulted: the index it would be judged against is not trusted.
                if (
                    marked
                    || (!_faulted && (next is null || next.ThreadId == threadId) && LinkMatches(key, threadId, parent))
                )
                    return;
                marked = true;
                _pending++;
                _epoch++;
            }
        }

        try
        {
            ExceptionDispatchInfo? failure = null;
            try
            {
                await mutate(Mark);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }

            // A canceled/failed atomic write may already have landed. Reread actual state after
            // the inner directory gate is released; never infer rollback from the exception.
            if (marked)
            {
                try
                {
                    await ReconcileAsync(threadId, key);
                }
                catch (Exception) when (failure is not null)
                {
                    // Preserve the original mutation error; unresolved index state still blocks reads.
                    failure.Throw();
                }
            }
            failure?.Throw();
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task ReconcileAsync(string threadId, string key)
    {
        await _publish.WaitAsync();
        var pending = true;
        try
        {
            var metadata = await inner.LoadMetadataAsync(threadId, CancellationToken.None);
            var childId = metadata?.ThreadId ?? threadId;
            var parent = ParentOf(metadata);
            bool changed;
            lock (_gate)
            {
                changed = !LinkMatches(key, childId, parent);
                if (changed)
                    Relink(key, childId, parent);
                _epoch++;
                _pending--;
                pending = false;
            }
            // Nothing reads the file back: a restart rebuilds from metadata. So reads go on while it is
            // written, and _publish keeps the index still and the writes in order.
            if (changed)
                await PersistAsync(_parents, CancellationToken.None);
        }
        catch
        {
            lock (_gate)
            {
                if (!_faulted)
                    _nextRepairAt = _time.GetUtcNow() + FaultRepairInterval;
                _faulted = true;
                if (pending)
                    _pending--;
            }
            throw;
        }
        finally
        {
            _publish.Release();
        }
        // Publication failure is latched separately from active writes. A successful mutation cannot clear
        // the fault; only a full rebuild from authoritative metadata can (RepairIfDueAsync, or a restart).
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ConversationListingRow>> ListConversationRowsAsync(
        IReadOnlySet<string> propertyKeys,
        ConversationListScope? scope = null,
        int limit = 50,
        int offset = 0,
        ConversationListOptions? options = null,
        CancellationToken ct = default
    ) => inner.ListConversationRowsAsync(propertyKeys, scope, limit, offset, options, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListThreadIdsByPrefixAsync(string prefix, CancellationToken ct = default) =>
        ConversationThreadIdLookup.ListThreadIdsByPrefixAsync(inner, prefix, ct);

    // These capabilities are declared unconditionally, so each member uses a helper that falls back
    // when the wrapped store lacks the corresponding optional capability, never a throw.
    /// <inheritdoc />
    public Task<IReadOnlyList<ConversationParentLink>> ListSubAgentParentLinksAsync(CancellationToken ct = default) =>
        SubAgentProvenance.ListParentLinksAsync(inner, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListDirectForkThreadIdsAsync(string threadId, CancellationToken ct = default) =>
        ConversationForks.FindDirectForksAsync(inner, threadId, ct);

    /// <inheritdoc />
    public Task AppendUsageAsync(
        ConversationUsageAggregate aggregate,
        IReadOnlyList<UsageRecord> changedRecords,
        CancellationToken ct = default
    ) => ConversationUsageProjection.SaveAsync(inner, aggregate, changedRecords, ct);

    /// <inheritdoc />
    public Task<ConversationUsageSnapshot?> LoadUsageAsync(string threadId, CancellationToken ct = default) =>
        ConversationUsageProjection.LoadSnapshotAsync(inner, threadId, ct);

    /// <summary>Reads current, tenant-eligible persisted nodes without a historical corpus scan.</summary>
    public async Task<IReadOnlyList<SubAgentSummary>> ReadChildrenAsync(
        string rootThreadId,
        bool recursive,
        CancellationToken ct = default
    )
    {
        await InitializeAsync(ct);
        await RepairIfDueAsync(ct);
        long lastSnapshotEpoch = 0;
        long lastCurrentEpoch = 0;
        var lastPendingCount = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            long epoch;
            var candidates = new Dictionary<string, string[]>(StringComparer.Ordinal);
            lock (_gate)
            {
                if (_faulted)
                    throw new InvalidOperationException(
                        "Hierarchy discovery has an unresolved metadata publication failure."
                    );
                if (_pending != 0)
                    throw new HierarchyBusyException
                    {
                        Reason = "pending_publication",
                        PendingCount = _pending,
                        Attempts = attempt + 1,
                        SnapshotEpoch = _epoch,
                        CurrentEpoch = _epoch,
                    };
                epoch = _epoch;
                var queue = new Queue<string>();
                var visited = new HashSet<string>(StringComparer.Ordinal) { rootThreadId };
                queue.Enqueue(rootThreadId);
                while (queue.TryDequeue(out var parent))
                {
                    var children = _children.TryGetValue(parent, out var ids) ? ids.ToArray() : [];
                    candidates[parent] = children;
                    if (!recursive)
                        break;
                    foreach (var child in children)
                        if (visited.Add(child))
                            queue.Enqueue(child);
                }
            }
            // Breadth first, one level at a time: the root and its children, then the children of the nodes
            // that level admitted, and so on. Each level is one store read when the store can batch, so a
            // direct read takes one connection rather than 2+N queued behind the store's writers. A level
            // holds only children of admitted nodes, so nothing below a rejected node is ever read.
            var found = new List<SubAgentSummary>();
            var discovered = new HashSet<string>(StringComparer.Ordinal) { rootThreadId };
            ConversationListScope? scope = null;
            List<string> parents = [rootThreadId];
            for (var depth = 0; parents.Count > 0; depth++)
            {
                ct.ThrowIfCancellationRequested();
                var level = new List<(string Parent, string Child)>();
                foreach (var parent in parents)
                {
                    foreach (var child in candidates.GetValueOrDefault(parent) ?? [])
                    {
                        if (discovered.Add(child))
                        {
                            level.Add((parent, child));
                        }
                    }
                }
                if (depth > 0 && level.Count == 0)
                {
                    break;
                }
                var children = level.Select(pair => pair.Child);
                var rows = await LoadRowsAsync(depth == 0 ? [rootThreadId, .. children] : [.. children], ct);
                if (depth == 0)
                {
                    var root = rows.GetValueOrDefault(rootThreadId);
                    scope = string.IsNullOrWhiteSpace(root?.TenantId)
                        ? null
                        : ConversationListScope.ForTenantIncludingUntenanted(root.TenantId);
                }
                parents = [];
                foreach (var (parent, child) in level)
                {
                    var row = rows.GetValueOrDefault(child);
                    if (row is null || (scope is not null && !scope.Admits(row)))
                    {
                        continue;
                    }
                    var node = SubAgentProvenance.TryProject(row, parent);
                    if (node is null)
                    {
                        continue;
                    }
                    found.Add(node with { Depth = depth + 1 });
                    if (recursive)
                    {
                        parents.Add(child);
                    }
                }
            }
            lock (_gate)
            {
                if (_faulted)
                    throw new InvalidOperationException(
                        "Hierarchy discovery has an unresolved metadata publication failure."
                    );
                if (_pending == 0 && epoch == _epoch)
                    return
                    [
                        .. found
                            .OrderBy(n => n.Depth)
                            .ThenBy(n => n.ParentThreadId, StringComparer.Ordinal)
                            .ThenBy(n => n.ThreadId, StringComparer.Ordinal),
                    ];
                lastSnapshotEpoch = epoch;
                lastCurrentEpoch = _epoch;
                lastPendingCount = _pending;
            }
        }
        throw new HierarchyBusyException
        {
            Reason = "retry_exhausted",
            PendingCount = lastPendingCount,
            Attempts = 3,
            SnapshotEpoch = lastSnapshotEpoch,
            CurrentEpoch = lastCurrentEpoch,
        };
    }

    // Each row as LoadMetadataAsync returns it, keyed by id; a missing row is absent. One store read when the
    // wrapped store can batch, a point read per id otherwise.
    private async Task<IReadOnlyDictionary<string, ThreadMetadata>> LoadRowsAsync(
        IReadOnlyCollection<string> threadIds,
        CancellationToken ct
    )
    {
        if (inner is IConversationMetadataBatchStore batch)
        {
            return await batch.LoadMetadataBatchAsync(threadIds, ct);
        }
        var rows = new Dictionary<string, ThreadMetadata>(StringComparer.Ordinal);
        foreach (var threadId in threadIds)
        {
            if (await inner.LoadMetadataAsync(threadId, ct) is { } row)
            {
                rows[threadId] = row;
            }
        }
        return rows;
    }

    public Task SaveMetadataAsync(string threadId, ThreadMetadata metadata, CancellationToken ct = default) =>
        MutateAsync(
            threadId,
            mark =>
            {
                mark(metadata);
                return inner.SaveMetadataAsync(threadId, metadata, ct);
            },
            ct
        );

    public Task UpdateMetadataAsync(
        string threadId,
        Func<ThreadMetadata?, ThreadMetadata> update,
        CancellationToken ct = default
    ) =>
        MutateAsync(
            threadId,
            mark =>
                inner.UpdateMetadataAsync(
                    threadId,
                    existing =>
                    {
                        var next = update(existing);
                        mark(next);
                        return next;
                    },
                    ct
                ),
            ct
        );

    public Task DeleteThreadAsync(string threadId, CancellationToken ct = default) =>
        MutateAsync(
            threadId,
            mark =>
            {
                mark(null);
                return inner.DeleteThreadAsync(threadId, ct);
            },
            ct
        );

    public Task<ThreadMetadata?> LoadMetadataAsync(string threadId, CancellationToken ct = default) =>
        inner.LoadMetadataAsync(threadId, ct);

    public Task AppendMessagesAsync(
        string threadId,
        IReadOnlyList<PersistedMessage> messages,
        CancellationToken ct = default
    ) => inner.AppendMessagesAsync(threadId, messages, ct);

    public Task<IReadOnlyList<PersistedMessage>> LoadMessagesAsync(string threadId, CancellationToken ct = default) =>
        inner.LoadMessagesAsync(threadId, ct);

    public Task ReplaceMessageAsync(string threadId, PersistedMessage replacement, CancellationToken ct = default) =>
        inner.ReplaceMessageAsync(threadId, replacement, ct);

    public Task<long> GetMessageWatermarkAsync(string threadId, CancellationToken ct = default) =>
        inner.GetMessageWatermarkAsync(threadId, ct);

    public Task<IReadOnlyList<PersistedMessage>> LoadMessageRangeAsync(
        string threadId,
        long fromSeq,
        long toSeq,
        int limit,
        CancellationToken ct = default
    ) => inner.LoadMessageRangeAsync(threadId, fromSeq, toSeq, limit, ct);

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

    public async Task<int> StampUnownedThreadsAsync(string quarantineTenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(quarantineTenantId);
        await InitializeAsync(ct);
        if (inner is IConversationOwnershipStore ownership)
        {
            lock (_gate)
            {
                _pending++;
                _epoch++;
            }
            try
            {
                return await ownership.StampUnownedThreadsAsync(quarantineTenantId, ct);
            }
            finally
            {
                lock (_gate)
                {
                    _pending--;
                    _epoch++;
                }
            }
        }

        WarnFallbackOnce(
            ref s_ownershipFallbackWarningLogged,
            "legacy tenant stamping",
            nameof(IConversationOwnershipStore)
        );
        var rows = await ListThreadsAsync(int.MaxValue, ct: ct);
        var count = 0;
        foreach (var row in rows.Where(m => m.TenantId is null))
        {
            await UpdateMetadataAsync(
                row.ThreadId,
                existing => (existing ?? row) with { TenantId = quarantineTenantId },
                ct
            );
            count++;
        }
        return count;
    }

    public Task<IReadOnlyList<string>> ListThreadIdsByTenantAsync(
        string tenantId,
        IReadOnlyCollection<string>? threadIds,
        CancellationToken ct = default
    ) => Capability<IConversationOwnershipStore>().ListThreadIdsByTenantAsync(tenantId, threadIds, ct);

    public async Task<int> AdoptThreadsAsync(
        string fromTenantId,
        string toTenantId,
        string? ownerUserId,
        IReadOnlyCollection<string>? threadIds,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fromTenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(toTenantId);
        var ids = await ListThreadIdsByTenantAsync(fromTenantId, threadIds, ct);
        foreach (var id in ids)
            await UpdateMetadataAsync(
                id,
                existing =>
                    (
                        existing
                        ?? new ThreadMetadata
                        {
                            ThreadId = id,
                            LastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        }
                    ) with
                    {
                        TenantId = toTenantId,
                        OwnerUserId = ownerUserId ?? existing?.OwnerUserId,
                    },
                ct
            );
        return ids.Count;
    }

    public Task UpsertRunLedgerAsync(RunLedgerEntry entry, CancellationToken ct = default) =>
        Capability<IRunLedgerStore>().UpsertRunLedgerAsync(entry, ct);

    public Task<RunLedgerEntry?> LoadRunLedgerAsync(string runId, CancellationToken ct = default) =>
        Capability<IRunLedgerStore>().LoadRunLedgerAsync(runId, ct);

    public Task<IReadOnlyList<RunLedgerEntry>> ListRunLedgerAsync(string threadId, CancellationToken ct = default) =>
        Capability<IRunLedgerStore>().ListRunLedgerAsync(threadId, ct);

    public Task RecordAcceptedInputAsync(
        string threadId,
        string inputId,
        DateTimeOffset acceptedAt,
        CancellationToken ct = default
    ) => Capability<IRunLedgerStore>().RecordAcceptedInputAsync(threadId, inputId, acceptedAt, ct);

    public Task RemoveAcceptedInputAsync(string threadId, string inputId, CancellationToken ct = default) =>
        Capability<IRunLedgerStore>().RemoveAcceptedInputAsync(threadId, inputId, ct);

    public Task<IReadOnlySet<string>> ListAcceptedInputIdsAsync(string threadId, CancellationToken ct = default) =>
        Capability<IRunLedgerStore>().ListAcceptedInputIdsAsync(threadId, ct);

    public Task RecordRunStartedAsync(RunLifecycleState state, CancellationToken ct = default) =>
        Capability<IRunLifecycleStore>().RecordRunStartedAsync(state, ct);

    public Task<RunLifecycleState?> LoadRunLifecycleAsync(string runId, CancellationToken ct = default) =>
        Capability<IRunLifecycleStore>().LoadRunLifecycleAsync(runId, ct);

    public Task<IReadOnlyList<RunLifecycleState>> ListRunLifecycleAsync(
        string threadId,
        CancellationToken ct = default
    ) => Capability<IRunLifecycleStore>().ListRunLifecycleAsync(threadId, ct);

    public Task<IReadOnlyList<RunLifecycleState>> ListNonTerminalRunsAsync(
        string threadId,
        CancellationToken ct = default
    ) => Capability<IRunLifecycleStore>().ListNonTerminalRunsAsync(threadId, ct);

    public Task<bool> TryMarkRunTerminalAsync(
        string runId,
        string outcome,
        int turnCount,
        DateTimeOffset terminalAt,
        CancellationToken ct = default
    ) => Capability<IRunLifecycleStore>().TryMarkRunTerminalAsync(runId, outcome, turnCount, terminalAt, ct);

    public Task<DeferredToolCallRecord> RecordDeferredToolCallAsync(
        string runId,
        DeferredToolCallRecord record,
        CancellationToken ct = default
    ) => Capability<IRunLifecycleStore>().RecordDeferredToolCallAsync(runId, record, ct);

    public Task<DeferredResolutionOutcome> TryResolveDeferredToolCallAsync(
        string threadId,
        string toolCallId,
        string resolutionFingerprint,
        string? childRunId,
        DateTimeOffset resolvedAt,
        CancellationToken ct = default
    ) =>
        Capability<IRunLifecycleStore>()
            .TryResolveDeferredToolCallAsync(threadId, toolCallId, resolutionFingerprint, childRunId, resolvedAt, ct);

    public Task<string?> AttachDeferredChildRunAsync(
        string threadId,
        string toolCallId,
        string childRunId,
        DateTimeOffset attachedAt,
        CancellationToken ct = default
    ) => Capability<IRunLifecycleStore>().AttachDeferredChildRunAsync(threadId, toolCallId, childRunId, attachedAt, ct);

    public Task<InputAcceptance?> TryReserveAcceptanceAsync(
        InputAcceptance acceptance,
        CancellationToken ct = default
    ) => Capability<IInputAcceptanceStore>().TryReserveAcceptanceAsync(acceptance, ct);

    public Task<InputAcceptance?> GetAcceptanceAsync(string threadId, string inputId, CancellationToken ct = default) =>
        Capability<IInputAcceptanceStore>().GetAcceptanceAsync(threadId, inputId, ct);

    public Task<bool> TryRecordOutcomeAsync(InputAcceptance acceptance, CancellationToken ct = default) =>
        Capability<IInputAcceptanceStore>().TryRecordOutcomeAsync(acceptance, ct);

    public Task<bool> TryReleaseAcceptanceAsync(
        string threadId,
        string inputId,
        Guid reservationId,
        CancellationToken ct = default
    ) => Capability<IInputAcceptanceStore>().TryReleaseAcceptanceAsync(threadId, inputId, reservationId, ct);
}
