using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// The host's <see cref="IConversationStore"/>, plus one-shot holds: the next <see cref="DeleteThreadAsync"/> of a
/// chosen thread, or the next metadata update that marks it deleted (a fork parent's delete), waits until released.
/// Lets a test act after a conversation delete has committed its sandboxes and before the store removes or hides the
/// thread. The run ledger is the wrapped store's, which a pooled agent needs.
/// </summary>
internal sealed class ThreadDeleteHoldStore(IConversationStore inner) : IConversationStore, IRunLedgerStore
{
    private Hold? _hold;
    private Hold? _markerHold;

    /// <summary>Replaces the registered conversation store with one that wraps it.</summary>
    public static ThreadDeleteHoldStore Install(IServiceCollection services)
    {
        var registered =
            services
                .LastOrDefault(descriptor => descriptor.ServiceType == typeof(IConversationStore))
                ?.ImplementationInstance as IConversationStore
            ?? throw new InvalidOperationException("The host registers no IConversationStore instance to wrap.");
        var holding = new ThreadDeleteHoldStore(registered);
        services.RemoveAll<IConversationStore>();
        services.AddSingleton<IConversationStore>(holding);
        return holding;
    }

    /// <summary>
    /// Holds the next delete of <paramref name="threadId"/>. <c>Entered</c> completes when it reaches the store;
    /// complete <c>Release</c> to let it go on.
    /// </summary>
    public (Task Entered, TaskCompletionSource Release) HoldNextDelete(string threadId)
    {
        var hold = new Hold(threadId);
        Volatile.Write(ref _hold, hold);
        return (hold.Entered.Task, hold.Release);
    }

    /// <summary>
    /// Holds the next metadata update that marks <paramref name="threadId"/> deleted, as a delete of a conversation
    /// with forks does. Other updates of the thread pass.
    /// </summary>
    public (Task Entered, TaskCompletionSource Release) HoldNextDeleteMarker(string threadId)
    {
        var hold = new Hold(threadId);
        Volatile.Write(ref _markerHold, hold);
        return (hold.Entered.Task, hold.Release);
    }

    public Task<ThreadMetadata?> LoadMetadataAsync(string threadId, CancellationToken ct = default) =>
        inner.LoadMetadataAsync(threadId, ct);

    public Task AppendMessagesAsync(
        string threadId,
        IReadOnlyList<PersistedMessage> messages,
        CancellationToken ct = default
    ) => inner.AppendMessagesAsync(threadId, messages, ct);

    public Task<IReadOnlyList<PersistedMessage>> LoadMessagesAsync(string threadId, CancellationToken ct = default) =>
        inner.LoadMessagesAsync(threadId, ct);

    public Task<long> GetMessageWatermarkAsync(string threadId, CancellationToken ct = default) =>
        inner.GetMessageWatermarkAsync(threadId, ct);

    public Task<IReadOnlyList<PersistedMessage>> LoadMessageRangeAsync(
        string threadId,
        long fromSeq,
        long toSeq,
        int limit,
        CancellationToken ct = default
    ) => inner.LoadMessageRangeAsync(threadId, fromSeq, toSeq, limit, ct);

    public Task ReplaceMessageAsync(string threadId, PersistedMessage replacement, CancellationToken ct = default) =>
        inner.ReplaceMessageAsync(threadId, replacement, ct);

    public Task NumberLegacyMessagesAsync(string threadId, CancellationToken ct = default) =>
        inner.NumberLegacyMessagesAsync(threadId, ct);

    public Task SaveMetadataAsync(string threadId, ThreadMetadata metadata, CancellationToken ct = default) =>
        inner.SaveMetadataAsync(threadId, metadata, ct);

    public async Task UpdateMetadataAsync(
        string threadId,
        Func<ThreadMetadata?, ThreadMetadata> update,
        CancellationToken ct = default
    )
    {
        if (
            Volatile.Read(ref _markerHold) is { } hold
            && string.Equals(hold.ThreadId, threadId, StringComparison.Ordinal)
        )
        {
            // The update is a pure function of the stored metadata, so a trial run shows whether it is the marker.
            var current = await inner.LoadMetadataAsync(threadId, ct);
            if (
                !ConversationLineage.IsDeleted(current)
                && ConversationLineage.IsDeleted(update(current))
                && ReferenceEquals(Interlocked.CompareExchange(ref _markerHold, null, hold), hold)
            )
            {
                _ = hold.Entered.TrySetResult();
                await hold.Release.Task.WaitAsync(ct);
            }
        }

        await inner.UpdateMetadataAsync(threadId, update, ct);
    }

    public async Task DeleteThreadAsync(string threadId, CancellationToken ct = default)
    {
        if (
            Volatile.Read(ref _hold) is { } hold
            && string.Equals(hold.ThreadId, threadId, StringComparison.Ordinal)
            && ReferenceEquals(Interlocked.CompareExchange(ref _hold, null, hold), hold)
        )
        {
            _ = hold.Entered.TrySetResult();
            await hold.Release.Task.WaitAsync(ct);
        }

        await inner.DeleteThreadAsync(threadId, ct);
    }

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

    private IRunLedgerStore Ledger =>
        inner as IRunLedgerStore
        ?? throw new InvalidOperationException("The wrapped conversation store keeps no run ledger.");

    public Task UpsertRunLedgerAsync(RunLedgerEntry entry, CancellationToken ct = default) =>
        Ledger.UpsertRunLedgerAsync(entry, ct);

    public Task<RunLedgerEntry?> LoadRunLedgerAsync(string runId, CancellationToken ct = default) =>
        Ledger.LoadRunLedgerAsync(runId, ct);

    public Task<IReadOnlyList<RunLedgerEntry>> ListRunLedgerAsync(string threadId, CancellationToken ct = default) =>
        Ledger.ListRunLedgerAsync(threadId, ct);

    public Task RecordAcceptedInputAsync(
        string threadId,
        string inputId,
        DateTimeOffset acceptedAt,
        CancellationToken ct = default
    ) => Ledger.RecordAcceptedInputAsync(threadId, inputId, acceptedAt, ct);

    public Task RemoveAcceptedInputAsync(string threadId, string inputId, CancellationToken ct = default) =>
        Ledger.RemoveAcceptedInputAsync(threadId, inputId, ct);

    public Task<IReadOnlySet<string>> ListAcceptedInputIdsAsync(string threadId, CancellationToken ct = default) =>
        Ledger.ListAcceptedInputIdsAsync(threadId, ct);

    private sealed record Hold(string ThreadId)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
