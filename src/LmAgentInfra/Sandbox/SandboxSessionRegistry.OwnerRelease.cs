using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using AchieveAi.LmDotnetTools.Sandbox;

namespace AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;

/// <summary>
/// Release of the dedicated sandboxes a conversation owns (<see cref="WorkspaceRef.OwnerThreadId"/>).
/// </summary>
/// <remarks>
/// <para>
/// A release is a delete or a retire. A delete (the conversation is going) deletes the owner's sandboxes on the
/// gateway, including the retired ones and a current one a restart forgot, which the owner's records name. A retire
/// (the conversation moves) deletes nothing: it marks the owner's records retired and drops the sessions from this
/// host, so they wait on the gateway until the conversation's own delete.
/// </para>
/// <para>
/// A release takes the owner's sessions out of their reusable slots at once, synchronously, and only then deletes
/// or retires them. From that moment the owner's next create gets a fresh sandbox, never one being released, and a
/// release never touches a sandbox created after it was called. A conversation delete is the exception: it takes them
/// out only once it commits, after the earlier releases, so one its caller abandons has taken nothing.
/// </para>
/// <para>
/// A session a delete took out is "retiring": it is tracked apart from the slots until the gateway confirms its
/// DELETE (a <c>404</c> counts as gone). A refused DELETE, a caller that stops waiting, or a fresh sandbox taking the
/// slot meanwhile cannot lose it: the next release of the owner and a workspace release or destroy delete it.
/// Disposal deletes nothing.
/// </para>
/// <para>
/// Releases of one owner run one at a time, in call order, and each runs to the end under
/// <see cref="CancellationToken.None"/>; a caller's token only stops the caller waiting. So a release joins the one
/// already running (a conversation delete's, say) instead of racing it with a second DELETE, and its
/// outcome is the gateway's real answer.
/// </para>
/// </remarks>
public sealed partial class SandboxSessionRegistry
{
    private enum OwnerReleaseKind
    {
        /// <summary>Deletes the owner's sandboxes on the gateway.</summary>
        Delete,

        /// <summary>Stops using them, records them as retired and sends the gateway nothing.</summary>
        Retire,
    }

    /// <summary>
    /// A conversation's sandbox delete, started by <see cref="StartDeletingOwnedSessions"/>. It reads the conversation's
    /// records after the owner's earlier releases, then commits to deleting what they name. Until it commits, its
    /// caller can abandon it (<see cref="TryAbandon"/>), and then it deletes nothing. Exactly one of the two happens.
    /// </summary>
    public sealed class OwnedSessionsDeletion
    {
        private const int Pending = 0;
        private const int Committed = 1;
        private const int Abandoned = 2;

        private readonly TaskCompletionSource _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Canceled when the delete is abandoned: the delete stops waiting for its records read and for the owner's
        /// slots still resolving. A store read that observes the token ends too; one that does not runs on, unawaited.
        /// </summary>
        private readonly CancellationTokenSource _abandoned = new();
        private int _state;
        private Action? _onAbandoned;

        /// <summary>
        /// Completes once the records are read and the delete is committed: delete the conversation then, as its
        /// records go with it. Faults when they could not be read. Canceled when the delete was abandoned first,
        /// including when the read then failed, or was still running when the abandonment ended the wait for it.
        /// </summary>
        public Task Read => _read.Task;

        /// <summary>
        /// The delete itself, which runs on in the background. Faults with a <see cref="SandboxException"/> when a
        /// sandbox could not be deleted; that one stays tracked, so a workspace release retries it.
        /// </summary>
        public Task Completion { get; private set; } = Task.CompletedTask;

        internal SandboxCredential? CallerCredential { get; }

        /// <summary>Canceled once the delete is abandoned: its waits end at once (see <see cref="_abandoned"/>).</summary>
        internal CancellationToken AbandonedToken => _abandoned.Token;

        /// <summary>Whether the delete was abandoned before it committed.</summary>
        internal bool IsAbandoned => Volatile.Read(ref _state) == Abandoned;

        /// <summary>The slots this delete claimed from a retire queued behind it (see ClaimPendingRetires).</summary>
        internal HashSet<Lazy<Task<SandboxSession>>> Claimed { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// The webhook secret removals of the claimed slots this delete deleted. They run off the owner's release
        /// queue, and <see cref="Completion"/> waits for them.
        /// </summary>
        internal List<(string SessionId, Task Eviction)> SecretRemovals { get; } = [];

        internal OwnedSessionsDeletion(SandboxCredential? callerCredential) => CallerCredential = callerCredential;

        /// <summary>
        /// Abandons the delete unless it already committed, for a caller that keeps the conversation (its records
        /// could not be read in time, or the caller went away). An abandoned delete deletes nothing and leaves the
        /// owner's sandboxes in use, so the kept conversation's next turn reuses them.
        /// </summary>
        /// <returns><see langword="false"/> when the delete had already committed: it goes on, and the caller should
        /// delete the conversation as well.</returns>
        public bool TryAbandon()
        {
            var state = Interlocked.CompareExchange(ref _state, Abandoned, Pending);
            if (state == Committed)
            {
                return false;
            }

            if (state == Pending)
            {
                Interlocked.Exchange(ref _onAbandoned, null)?.Invoke();
                // Off this thread: the caller may be in an exception filter, and the read's continuation runs on.
                _ = _abandoned.CancelAsync();
            }

            return true;
        }

        internal void Start(Task completion, Action onAbandoned)
        {
            Completion = completion;
            _onAbandoned = onAbandoned;
        }

        /// <summary>Commits to the delete unless it was abandoned. Call before deleting or taking out anything.</summary>
        internal bool TryCommit() => Interlocked.CompareExchange(ref _state, Committed, Pending) == Pending;

        internal void SetRead() => _read.TrySetResult();

        internal void SetAbandonedSeen() => _read.TrySetCanceled();

        internal void SetReadFailed(Exception ex) => _read.TrySetException(ex);
    }

    /// <summary>
    /// Sessions an owner release took out of <see cref="_sessions"/> whose DELETE is not confirmed yet. Keyed by the
    /// creation slot itself (reference identity), so a create still in flight is tracked too, with the key it was
    /// published under.
    /// </summary>
    private readonly ConcurrentDictionary<
        Lazy<Task<SandboxSession>>,
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId)
    > _retiringSessions = new();

    /// <summary>
    /// Sessions a retire took out of their slots and has not reached yet, keyed as <see cref="_retiringSessions"/>. A
    /// conversation delete that commits first claims its owner's (see <see cref="ClaimPendingRetires"/>): the retire
    /// is queued behind that delete, so it would otherwise evict them only after the delete, which never saw them.
    /// </summary>
    private readonly ConcurrentDictionary<
        Lazy<Task<SandboxSession>>,
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId)
    > _pendingRetires = new();

    /// <summary>Guards <see cref="_ownerReleaseTails"/> and makes take-out plus enqueue one step.</summary>
    private readonly object _ownerReleaseLock = new();

    /// <summary>The last release queued per owner; the next one runs after it. Guarded by <see cref="_ownerReleaseLock"/>.</summary>
    private readonly Dictionary<string, Task> _ownerReleaseTails = new(StringComparer.Ordinal);

    /// <summary>
    /// Per owner, a running release that commits a change (see
    /// <see cref="ReleaseOwnedSessionsAsync(string, string, Func{Task}, CancellationToken)"/>) or that retires. The
    /// owner's creates wait for it.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task> _ownerFences = new(StringComparer.Ordinal);

    /// <summary>
    /// Per owner, the working directory its last committed move left. Set before that release ends, so every create
    /// that waited for it, and every later one, reads it (see <see cref="ResolveOwnerMove"/>).
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _ownerMovedTo = new(StringComparer.Ordinal);

    /// <summary>
    /// Per owner, the running release of a conversation being deleted. Its confirmed deletes leave the owner's records
    /// alone: the conversation's own delete races them, and a record write that loaded the metadata just before that
    /// delete would write the deleted conversation back.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task> _ownersBeingDeleted = new(StringComparer.Ordinal);

    /// <summary>
    /// Stops the dedicated sandboxes <paramref name="threadId"/> owns and confirms each is gone. Only the container
    /// goes: the workspace files are the gateway's mount and stay, and the conversation keeps its history; its next
    /// turn creates a fresh sandbox. A no-op when the thread owns none. See the type remarks for ordering and
    /// cancellation.
    /// </summary>
    /// <exception cref="SandboxException">A sandbox could not be stopped; it is still tracked, so a retry deletes it.</exception>
    public Task ReleaseOwnedSessionsAsync(string threadId, CancellationToken ct = default) =>
        ReleaseOwnedSessionsCoreAsync(threadId, movedToWorkingDir: null, commit: null, OwnerReleaseKind.Delete, ct);

    /// <summary>
    /// Starts deleting every sandbox <paramref name="threadId"/> owns, for a conversation being deleted: the ones this
    /// host tracks, and the ones its records name that this host no longer tracks (the ones a move retired, and the
    /// current one a restart forgot). Each recorded one is deleted under the credential of the app it was created
    /// under: <paramref name="callerCredential"/> or this host's own, whichever has that app id. One neither has is
    /// logged and left on the gateway.
    /// </summary>
    /// <remarks>
    /// Queued before this returns, behind every earlier release of the owner. Unlike other releases it takes the
    /// owner's sessions out of their slots only once it has read the records and committed, after those earlier
    /// releases: a sandbox an earlier retire evicted, or one created and retired just before, is read too, and an
    /// abandoned delete (<see cref="OwnedSessionsDeletion.TryAbandon"/>) has taken nothing. Delete the conversation
    /// only once <see cref="OwnedSessionsDeletion.Read"/> completes: its records go with it.
    /// </remarks>
    public OwnedSessionsDeletion StartDeletingOwnedSessions(string threadId, SandboxCredential? callerCredential)
    {
        var deletion = new OwnedSessionsDeletion(callerCredential);
        var release = ReleaseOwnedSessionsCoreAsync(
            threadId,
            movedToWorkingDir: null,
            commit: null,
            OwnerReleaseKind.Delete,
            CancellationToken.None,
            deletion
        );
        var completion = FinishDeletionAsync(release, deletion);
        // Observed here: a delete whose records read failed reports that through Read, and its caller (a 503) never
        // waits on Completion.
        _ = completion.ContinueWith(
            task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        // An abandoned delete stops holding back the owner's record writes at once: the kept conversation's next
        // sandbox must be recorded, even while this delete still waits behind an earlier release.
        deletion.Start(
            completion,
            () => _ = _ownersBeingDeleted.TryRemove(new KeyValuePair<string, Task>(threadId, release))
        );
        return deletion;
    }

    /// <summary>
    /// The delete's completion: its release, which settles the owner's release queue, then the secret removals that
    /// release started off that queue (<see cref="OwnedSessionsDeletion.SecretRemovals"/>).
    /// </summary>
    private async Task FinishDeletionAsync(Task release, OwnedSessionsDeletion deletion)
    {
        try
        {
            await release.ConfigureAwait(false);
        }
        finally
        {
            await JoinEvictionsAsync(deletion.SecretRemovals, rethrowFirstFault: release.IsCompletedSuccessfully)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Retires the dedicated sandboxes <paramref name="threadId"/> owns: this host stops using them and sends the
    /// gateway nothing, so no DELETE wipes the workspace's command output for the other sandboxes on it (SBX#372).
    /// Each stays paired with the conversation, recorded as retired, and sleeps on the gateway until the conversation
    /// is deleted. Its webhook secret stays too, for a command it still runs. The owner's next turn creates a fresh
    /// sandbox. A no-op on the gateway when the thread owns none.
    /// </summary>
    public Task RetireOwnedSessionsAsync(string threadId, CancellationToken ct = default) =>
        ReleaseOwnedSessionsCoreAsync(threadId, movedToWorkingDir: null, commit: null, OwnerReleaseKind.Retire, ct);

    /// <summary>
    /// As <see cref="RetireOwnedSessionsAsync(string, CancellationToken)"/>, and then runs <paramref name="commit"/>
    /// (the caller storing <paramref name="movedToWorkingDir"/>), with the same hold on the owner's next sandbox as
    /// <see cref="ReleaseOwnedSessionsAsync(string, string, Func{Task}, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="Exception">The retirement could not be recorded; nothing was committed.</exception>
    public Task RetireOwnedSessionsAsync(
        string threadId,
        string movedToWorkingDir,
        Func<Task> commit,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(movedToWorkingDir);
        ArgumentNullException.ThrowIfNull(commit);
        return ReleaseOwnedSessionsCoreAsync(threadId, movedToWorkingDir, commit, OwnerReleaseKind.Retire, ct);
    }

    /// <summary>
    /// As <see cref="ReleaseOwnedSessionsAsync(string, CancellationToken)"/>, and then, only when every sandbox is
    /// confirmed gone, runs <paramref name="commit"/> (the caller storing <paramref name="movedToWorkingDir"/> as the
    /// owner's working directory). Until that release ends the owner's next sandbox is held back, so it is created from
    /// what was committed, or, when the release fails, from what was there before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The take-out happens before this returns. Call it where no new agent for the owner can be admitted (the agent
    /// pool's per-thread lock), so the release covers exactly the sandboxes of the agents already gone.
    /// </para>
    /// <para>
    /// Once committed, an owner create that still asks for another directory is re-resolved to
    /// <paramref name="movedToWorkingDir"/>. Such a ref was captured before the move (by a refresh, a liveness
    /// recreate or a tool call of an agent built earlier), and must not put the old directory back in the slot.
    /// </para>
    /// </remarks>
    /// <param name="threadId">The owner.</param>
    /// <param name="movedToWorkingDir">The working directory <paramref name="commit"/> stores, in the form the
    /// owner's <see cref="WorkspaceRef.WorkingDir"/> carries.</param>
    /// <param name="commit">Stores the move. Runs only after every sandbox is confirmed gone.</param>
    /// <param name="ct">Stops the caller waiting; the release itself runs to the end.</param>
    /// <exception cref="SandboxException">A sandbox could not be stopped; nothing was committed.</exception>
    public Task ReleaseOwnedSessionsAsync(
        string threadId,
        string movedToWorkingDir,
        Func<Task> commit,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(movedToWorkingDir);
        ArgumentNullException.ThrowIfNull(commit);
        return ReleaseOwnedSessionsCoreAsync(threadId, movedToWorkingDir, commit, OwnerReleaseKind.Delete, ct);
    }

    private Task ReleaseOwnedSessionsCoreAsync(
        string threadId,
        string? movedToWorkingDir,
        Func<Task>? commit,
        OwnerReleaseKind kind,
        CancellationToken ct,
        OwnedSessionsDeletion? deletion = null
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);

        Task release;
        lock (_ownerReleaseLock)
        {
            var retired =
                new List<(
                    Lazy<Task<SandboxSession>> Slot,
                    (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) Key
                )>();
            // A conversation delete takes them out only once it commits (see StartDeletingOwnedSessions).
            if (deletion is null)
            {
                TakeOutOwnerSessions(threadId, kind == OwnerReleaseKind.Retire ? retired : null);
            }
            else
            {
                // Marked before the release can run; replaced by the release itself below.
                _ownersBeingDeleted[threadId] = Task.CompletedTask;
            }

            var previous = _ownerReleaseTails.GetValueOrDefault(threadId) ?? Task.CompletedTask;
            // On the thread pool: the caller may hold a lock, and the deletes are I/O.
            release =
                kind == OwnerReleaseKind.Retire
                    ? Task.Run(() => RunOwnerRetireAsync(threadId, previous, retired, movedToWorkingDir, commit))
                    : Task.Run(() => RunOwnerReleaseAsync(threadId, previous, movedToWorkingDir, commit, deletion));
            _ownerReleaseTails[threadId] = release;
            // A retire fences even without a commit: it marks every record of the owner retired, so a sandbox created
            // meanwhile would be recorded current and then marked retired with the rest.
            if (commit is not null || kind == OwnerReleaseKind.Retire)
            {
                _ownerFences[threadId] = release;
            }

            if (deletion is not null)
            {
                _ownersBeingDeleted[threadId] = release;
            }
        }

        _ = release.ContinueWith(
            finished => ForgetOwnerRelease(threadId, finished),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        return ct.CanBeCanceled ? release.WaitAsync(ct) : release;
    }

    /// <summary>
    /// Takes the owner's sessions out of their slots: into <paramref name="retired"/> for a retire, otherwise into
    /// <see cref="_retiringSessions"/> to be deleted. Call under <see cref="_ownerReleaseLock"/>.
    /// </summary>
    private void TakeOutOwnerSessions(
        string threadId,
        List<(
            Lazy<Task<SandboxSession>> Slot,
            (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) Key
        )>? retired
    )
    {
        foreach (var entry in _sessions)
        {
            if (
                string.Equals(entry.Key.OwnerThreadId, threadId, StringComparison.Ordinal) && _sessions.TryRemove(entry)
            )
            {
                if (retired is not null)
                {
                    retired.Add((entry.Value, entry.Key));
                    _pendingRetires[entry.Value] = entry.Key;
                }
                else
                {
                    _retiringSessions[entry.Value] = entry.Key;
                }
            }
        }
    }

    /// <summary>
    /// Moves the sessions of <paramref name="threadId"/> that a retire queued behind its committing delete took out,
    /// and has not reached, into <see cref="_retiringSessions"/> and <paramref name="claimed"/>: the delete deletes them,
    /// and that retire skips them. Call under <see cref="_ownerReleaseLock"/>.
    /// </summary>
    private void ClaimPendingRetires(string threadId, HashSet<Lazy<Task<SandboxSession>>> claimed)
    {
        foreach (var (slot, key) in _pendingRetires)
        {
            if (
                string.Equals(key.OwnerThreadId, threadId, StringComparison.Ordinal)
                && _pendingRetires.TryRemove(slot, out _)
            )
            {
                _retiringSessions[slot] = key;
                _ = claimed.Add(slot);
            }
        }
    }

    /// <summary>
    /// Waits until no release that commits a change or retires for <paramref name="threadId"/> is running, so a caller
    /// that reads the owner's committed state next (its working directory, say) reads the outcome, not the state the
    /// release is replacing. Completes at once when none is running. A failed release committed nothing, so its
    /// failure is not rethrown here.
    /// </summary>
    /// <remarks>
    /// Covers a thread that owns no sandbox yet too (a shared-sandbox thread moving to a dedicated one): the fence is
    /// keyed by the thread, not by its sessions.
    /// </remarks>
    public async Task WaitForOwnerMoveAsync(string threadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        if (!_ownerFences.TryGetValue(threadId, out var fence))
        {
            return;
        }

        try
        {
            await fence.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A failed release committed nothing: what was there before still holds.
        }
    }

    private async Task RunOwnerReleaseAsync(
        string threadId,
        Task previous,
        string? movedToWorkingDir,
        Func<Task>? commit,
        OwnedSessionsDeletion? deletion
    )
    {
        if (deletion is not null)
        {
            _logger.LogInformation(
                "Deleting the sandboxes of owner {OwnerThreadId} once its earlier releases finish",
                threadId
            );
        }

        // Whatever an earlier release left is retried below.
        await AwaitPreviousReleaseAsync(previous).ConfigureAwait(false);

        if (deletion is not null && !await TryCommitDeletionAsync(threadId, deletion).ConfigureAwait(false))
        {
            return;
        }

        var (failures, lastFailure) = await DeleteRetiringAsync(
                [
                    .. _retiringSessions.Where(entry =>
                        string.Equals(entry.Value.OwnerThreadId, threadId, StringComparison.Ordinal)
                    ),
                ],
                deletion: deletion
            )
            .ConfigureAwait(false);
        if (lastFailure is not null)
        {
            throw ReleaseFailure(failures, $"of thread '{threadId}'", lastFailure);
        }

        await CommitOwnerMoveAsync(threadId, movedToWorkingDir, commit).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the owner's previous release. Its failure is not rethrown: that release reported its own outcome to
    /// its callers.
    /// </summary>
    private static async Task AwaitPreviousReleaseAsync(Task previous)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // Reported to that release's callers.
        }
    }

    /// <summary>
    /// Reads the owner's records for a conversation delete and, unless its caller abandoned it, commits to it: takes
    /// the owner's sessions out of their slots and tracks every recorded one this host no longer does. Runs after the
    /// earlier releases: a sandbox one of them retired is no longer tracked, so only its record names it now.
    /// </summary>
    /// <returns><see langword="false"/> when the delete was abandoned: nothing was taken, and nothing is deleted.</returns>
    /// <exception cref="Exception">The records could not be read; nothing was taken.</exception>
    private async Task<bool> TryCommitDeletionAsync(string threadId, OwnedSessionsDeletion deletion)
    {
        IReadOnlyList<OwnedSandboxRecord> records;
        try
        {
            records = await ReadRecordsForDeletionAsync(threadId, deletion).ConfigureAwait(false);
        }
        catch (Exception ex) when (!deletion.IsAbandoned)
        {
            // Nothing is deleted: the caller keeps the conversation, and with it the records a retry reads.
            deletion.SetReadFailed(ex);
            throw;
        }
        catch (Exception ex)
        {
            // Abandoned while reading: handled below, as an abandonment after the read is.
            if (ex is not OperationCanceledException)
            {
                LogAbandonedRecordsReadFailure(threadId, ex);
            }

            records = [];
        }

        // Commits only once none of the owner's slots is still creating or adopting, all in one step under the lock:
        // a slot that resolves to a recorded sandbox then names it, so its record is not tracked a second time, and no
        // new slot of the owner falls between the check and the take-out. The wait comes before the commit, so an
        // abandonment ends it and the conversation, with its records, is kept.
        while (true)
        {
            List<Lazy<Task<SandboxSession>>> unresolved;
            lock (_ownerReleaseLock)
            {
                unresolved = deletion.IsAbandoned ? [] : UnresolvedOwnerSlots(threadId);
                if (unresolved.Count == 0)
                {
                    if (!deletion.TryCommit())
                    {
                        _logger.LogInformation(
                            "Not deleting the sandboxes of owner {OwnerThreadId}: the conversation delete was abandoned "
                                + "and the conversation is kept",
                            threadId
                        );
                        deletion.SetAbandonedSeen();
                        return false;
                    }

                    TakeOutOwnerSessions(threadId, retired: null);
                    ClaimPendingRetires(threadId, deletion.Claimed);
                    TrackPersistedForDelete(threadId, records, deletion.CallerCredential);
                    break;
                }
            }

            _logger.LogInformation(
                "Deleting the sandboxes of owner {OwnerThreadId} once the {SlotCount} still being created or adopted "
                    + "resolve",
                threadId,
                unresolved.Count
            );
            // A slot's factory publishes its creation task at once (see GetOrAddSlot), so reading the value blocks
            // nothing here even while a create or adoption is stuck in synchronous I/O, and an abandonment ends the
            // wait at once.
            try
            {
                await Task.WhenAll(unresolved.Select(slot => ObserveSlotAsync(slot, deletion.AbandonedToken)))
                    .WaitAsync(deletion.AbandonedToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deletion.AbandonedToken.IsCancellationRequested)
            {
                // Abandoned while waiting: seen at the top of the loop.
            }
        }

        deletion.SetRead();
        return true;
    }

    /// <summary>
    /// The slots of <paramref name="threadId"/> still creating or adopting: in use, taken out by a retire that has not
    /// run yet, or being deleted. Call under <see cref="_ownerReleaseLock"/>.
    /// </summary>
    private List<Lazy<Task<SandboxSession>>> UnresolvedOwnerSlots(string threadId)
    {
        static bool Unresolved(Lazy<Task<SandboxSession>> slot) => !slot.IsValueCreated || !slot.Value.IsCompleted;

        bool Owned((string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) key) =>
            string.Equals(key.OwnerThreadId, threadId, StringComparison.Ordinal);

        return
        [
            .. _sessions.Where(entry => Owned(entry.Key) && Unresolved(entry.Value)).Select(entry => entry.Value),
            .. _pendingRetires.Where(entry => Owned(entry.Value) && Unresolved(entry.Key)).Select(entry => entry.Key),
            .. _retiringSessions.Where(entry => Owned(entry.Value) && Unresolved(entry.Key)).Select(entry => entry.Key),
        ];
    }

    /// <summary>
    /// Completes once <paramref name="slot"/> resolves, either way, or once <paramref name="abandoned"/> is cancelled:
    /// an abandoned delete leaves nothing waiting on a stalled create.
    /// </summary>
    private static async Task ObserveSlotAsync(Lazy<Task<SandboxSession>> slot, CancellationToken abandoned)
    {
        try
        {
            _ = await slot.Value.WaitAsync(abandoned).ConfigureAwait(false);
        }
        catch
        {
            // A create that failed left no sandbox: a record that names it is tracked for the delete as usual. An
            // abandonment is seen by the caller.
        }
    }

    /// <summary>
    /// Reads the owner's records for <paramref name="deletion"/>, off the owner's release queue: an abandonment ends
    /// the wait at once, even for a store read that does not observe cancellation (a SQLite read runs synchronously
    /// past its cancellation check), so a hung read holds back none of the owner's later releases.
    /// </summary>
    /// <exception cref="OperationCanceledException">The delete was abandoned first.</exception>
    private async Task<IReadOnlyList<OwnedSandboxRecord>> ReadRecordsForDeletionAsync(
        string threadId,
        OwnedSessionsDeletion deletion
    )
    {
        if (_ownedSandboxes is not { } store)
        {
            return [];
        }

        var abandoned = deletion.AbandonedToken;
        var read = Task.Run(() => store.LoadAsync(threadId, abandoned), CancellationToken.None);
        try
        {
            return await read.WaitAsync(abandoned).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (abandoned.IsCancellationRequested)
        {
            // The read may run on: observe how it ends, and log a failure, which nothing else would see.
            _ = read.ContinueWith(
                late =>
                {
                    if (late.Exception?.GetBaseException() is { } failure and not OperationCanceledException)
                    {
                        LogAbandonedRecordsReadFailure(threadId, failure);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            throw;
        }
    }

    private void LogAbandonedRecordsReadFailure(string threadId, Exception failure) =>
        _logger.LogWarning(
            failure,
            "The sandbox records read of owner {OwnerThreadId} failed after its conversation delete was abandoned; "
                + "nothing is deleted and the conversation is kept",
            threadId
        );

    /// <summary>
    /// Runs <paramref name="commit"/>, when there is one, then publishes <paramref name="movedToWorkingDir"/> as the
    /// owner's directory. A failed commit publishes nothing.
    /// </summary>
    private async Task CommitOwnerMoveAsync(string threadId, string? movedToWorkingDir, Func<Task>? commit)
    {
        if (commit is null)
        {
            return;
        }

        await commit().ConfigureAwait(false);
        // Before this release ends: the creates waiting on its fence re-resolve to it as soon as they wake.
        _ownerMovedTo[threadId] = movedToWorkingDir!;
    }

    private async Task RunOwnerRetireAsync(
        string threadId,
        Task previous,
        IReadOnlyList<(
            Lazy<Task<SandboxSession>> Slot,
            (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) Key
        )> retired,
        string? movedToWorkingDir,
        Func<Task>? commit
    )
    {
        await AwaitPreviousReleaseAsync(previous).ConfigureAwait(false);

        // A conversation delete that committed meanwhile claimed the ones it found here, and deleted them.
        retired = [.. retired.Where(entry => _pendingRetires.TryRemove(entry.Slot, out _))];
        var sessions =
            new List<(
                SandboxSession Session,
                (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) Key
            )>();
        foreach (var (slot, key) in retired)
        {
            try
            {
                // Usually complete. A create still in flight is awaited, then retired: skipped, it would live on as the
                // owner's current sandbox in a directory the owner moved away from. Its record is written by then.
                sessions.Add((await slot.Value.ConfigureAwait(false), key));
            }
            catch
            {
                // A create that failed left no sandbox.
            }
        }

        try
        {
            // Every record, not only the sessions taken out above: a current one a restart forgot is just as old.
            // Recorded before the sessions are evicted, as a delete is confirmed before them: the eviction releases
            // their client, which ends any call still in flight on them, such as a liveness probe.
            if (_ownedSandboxes is not null)
            {
                await _ownedSandboxes
                    .UpdateAsync(
                        threadId,
                        records => [.. records.Select(record => record with { Retired = true })],
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            // Out of their slots either way, so out of every other map too. Unrecorded, a session stays its owner's
            // current one, which the owner's next turn reuses.
            foreach (var (session, key) in sessions)
            {
                _ = _replacedSessions.TryRemove(key, out _);
                await EvictSessionStateAsync(session, retire: true).ConfigureAwait(false);
            }
        }

        foreach (var (session, _) in sessions)
        {
            _logger.LogInformation(
                "Retired sandbox session {SessionId} of owner {OwnerThreadId}: no DELETE, it stays on the gateway "
                    + "until the conversation is deleted",
                session.SessionId,
                threadId
            );
        }

        await CommitOwnerMoveAsync(threadId, movedToWorkingDir, commit).ConfigureAwait(false);
    }

    /// <summary>
    /// Tracks, as retiring under <paramref name="owner"/>, every sandbox <paramref name="persisted"/> records that this
    /// host does not track already, so the owner's delete deletes it with the rest. Each id once, however often it is
    /// recorded. Call under <see cref="_ownerReleaseLock"/>.
    /// </summary>
    private void TrackPersistedForDelete(
        string owner,
        IReadOnlyList<OwnedSandboxRecord> persisted,
        SandboxCredential? callerCredential
    )
    {
        var known = _retiringSessions
            .Keys.Where(slot => slot.IsValueCreated && slot.Value.IsCompletedSuccessfully)
            .Select(slot => slot.Value.Result.SessionId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var record in persisted)
        {
            if (_sessionsById.ContainsKey(record.SessionId) || !known.Add(record.SessionId))
            {
                continue;
            }

            SandboxCredential? found =
                callerCredential is { } caller && string.Equals(caller.AppId, record.AppId, StringComparison.Ordinal)
                    ? caller
                : string.Equals(_defaultCredential.AppId, record.AppId, StringComparison.Ordinal) ? _defaultCredential
                : null;
            if (found is not { } credential)
            {
                _logger.LogWarning(
                    "Cannot delete sandbox session {SessionId} of owner {OwnerThreadId}: it was created under app "
                        + "{AppId}, and neither the caller nor this host has that app's credential. It stays on the gateway",
                    record.SessionId,
                    owner,
                    record.AppId
                );
                continue;
            }

            // Registered as a session of that credential, so the delete below resolves it and the eviction after the
            // DELETE releases the client reference taken here.
            _ = AcquireClientForSession(credential);
            _sessionCredentials[record.SessionId] = credential;
            var session = new SandboxSession(
                record.WorkspaceId,
                record.SessionId,
                record.GatewayWorkspace,
                HostPath: string.Empty,
                WorkspaceWorkingDir: record.WorkingDir,
                ReadOnlyEgress: record.ReadOnlyEgress,
                OwnerThreadId: owner
            );
            _retiringSessions[new Lazy<Task<SandboxSession>>(Task.FromResult(session))] = (
                record.WorkspaceId,
                record.AppId,
                record.ReadOnlyEgress,
                owner
            );
            _logger.LogInformation(
                "Deleting sandbox session {SessionId} of owner {OwnerThreadId} that this host no longer tracked "
                    + "(retired: {Retired})",
                record.SessionId,
                owner,
                record.Retired
            );
        }
    }

    /// <summary>
    /// The owner create <paramref name="workspaceRef"/> should run: re-resolved to the directory the owner's last
    /// committed move left when it asks for another. A ref with no owner, or an owner that never moved, is unchanged.
    /// </summary>
    /// <remarks>Call under <see cref="_ownerReleaseLock"/> with the slot lookup, so no take-out falls in between.</remarks>
    private WorkspaceRef ResolveOwnerMove(WorkspaceRef workspaceRef)
    {
        if (
            workspaceRef.OwnerThreadId is not { } owner
            || !_ownerMovedTo.TryGetValue(owner, out var movedTo)
            || string.Equals(workspaceRef.WorkingDir, movedTo, StringComparison.Ordinal)
        )
        {
            return workspaceRef;
        }

        _logger.LogInformation(
            "Sandbox create for owner {OwnerThreadId} asked for working directory {StaleWorkingDir}, captured before "
                + "the owner moved; creating in {WorkingDir}",
            owner,
            workspaceRef.WorkingDir,
            movedTo
        );
        return workspaceRef with { WorkingDir = movedTo };
    }

    /// <summary>
    /// Deletes one retiring session and forgets it once the gateway confirms. Returns the refusal, leaving it tracked,
    /// when the gateway refuses.
    /// </summary>
    private async Task<SandboxException?> TryDeleteRetiringAsync(
        Lazy<Task<SandboxSession>> retiring,
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) key
    )
    {
        var (_, lastFailure) = await DeleteRetiringAsync([new(retiring, key)]).ConfigureAwait(false);
        return lastFailure;
    }

    /// <summary>
    /// Deletes the retiring sessions of <paramref name="batch"/> and forgets each the gateway confirms gone, with one
    /// DELETE per sandbox: a slot that resolves to a sandbox this batch already sent a DELETE for (two adoptions of one
    /// record, say) takes that outcome without another. A refused sandbox stays tracked, every slot of it. Resolved
    /// slots go first, and one still being created or adopted is taken when it resolves, so it holds back no other
    /// sandbox's DELETE. A slot <paramref name="deletion"/> claimed from a queued retire has its webhook secret removed
    /// off this batch: the retire it was claimed from would not have touched the store (see
    /// <see cref="StartForgettingDeletedSlot"/>).
    /// </summary>
    /// <returns>How many sandboxes the gateway refused, and the last refusal.</returns>
    private async Task<(int Failures, SandboxException? LastFailure)> DeleteRetiringAsync(
        IEnumerable<
            KeyValuePair<
                Lazy<Task<SandboxSession>>,
                (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId)
            >
        > batch,
        CancellationToken ct = default,
        OwnedSessionsDeletion? deletion = null
    )
    {
        var waiting = batch.ToList();
        // Per sandbox id: null once the gateway confirmed it gone, else its refusal.
        var outcomes = new Dictionary<string, SandboxException?>(StringComparer.Ordinal);
        // Each distinct session object is evicted once: two adoptions of one record are two objects for one id.
        var evicted = new HashSet<SandboxSession>(ReferenceEqualityComparer.Instance);
        // Run off this loop and awaited at the end: a cleanup stalled on its record write (a store open held by an
        // adoption, say) holds back no other sandbox's DELETE.
        var evictions = new List<(string SessionId, Task Eviction)>();
        var failures = 0;
        SandboxException? lastFailure = null;
        var completed = false;
        try
        {
            while (waiting.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                // A slot's factory publishes its task at once (see GetOrAddSlot), so reading each value blocks nothing.
                var next = waiting.FindIndex(entry => entry.Key.Value.IsCompleted);
                if (next < 0)
                {
                    // Each slot is watched through a continuation that a token removes from it again: ct when it
                    // cancels, else this wait's own once a slot resolved. A WhenAny over the slot tasks themselves
                    // stays attached to every unresolved slot after a cancelled wait, so a slot stuck creating or
                    // adopting would keep one more for each cancelled workspace release. The top of the loop then
                    // throws the cancellation.
                    using (var watch = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        _ = await Task.WhenAny(
                                waiting.Select(entry =>
                                    entry.Key.Value.ContinueWith(
                                        static _ => { },
                                        watch.Token,
                                        TaskContinuationOptions.ExecuteSynchronously,
                                        TaskScheduler.Default
                                    )
                                )
                            )
                            .ConfigureAwait(false);
                        await watch.CancelAsync().ConfigureAwait(false);
                    }

                    continue;
                }

                var (retiring, key) = waiting[next];
                waiting.RemoveAt(next);
                SandboxSession session;
                try
                {
                    session = await retiring.Value.ConfigureAwait(false);
                }
                catch
                {
                    // A create that failed left no sandbox.
                    _ = _retiringSessions.TryRemove(retiring, out _);
                    continue;
                }

                var firstForSandbox = !outcomes.TryGetValue(session.SessionId, out var refused);
                if (firstForSandbox)
                {
                    refused = await TryDeleteRetiringSandboxAsync(session, key.OwnerThreadId).ConfigureAwait(false);
                    outcomes[session.SessionId] = refused;
                }

                if (firstForSandbox && refused is not null)
                {
                    failures++;
                    lastFailure = refused;
                }

                if (refused is null)
                {
                    StartForgettingDeletedSlot(retiring, key, session, evicted, evictions, deletion);
                }
            }

            completed = true;
        }
        finally
        {
            // Every cleanup started here finishes before this returns, a cancelled exit included: its slot is already
            // forgotten, so a retry would not join it.
            await JoinEvictionsAsync(evictions, rethrowFirstFault: completed).ConfigureAwait(false);
        }

        return (failures, lastFailure);
    }

    /// <summary>
    /// Forgets <paramref name="retiring"/>, whose sandbox the gateway confirmed gone, and starts clearing the local
    /// state of <paramref name="session"/> once, off the caller's loop. Only the caller that forgets a slot clears its
    /// state: a workspace release may have deleted it meanwhile.
    /// </summary>
    /// <remarks>
    /// A slot <paramref name="deletion"/> claimed from a queued retire has its webhook secret removed after that, into
    /// <see cref="OwnedSessionsDeletion.SecretRemovals"/> rather than <paramref name="evictions"/>: the retire would
    /// have left the store alone, so the owner's release queue does not await that removal itself; a create waiting on
    /// the store lock can still hold a later release of the same owner.
    /// </remarks>
    private void StartForgettingDeletedSlot(
        Lazy<Task<SandboxSession>> retiring,
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) key,
        SandboxSession session,
        HashSet<SandboxSession> evicted,
        List<(string SessionId, Task Eviction)> evictions,
        OwnedSessionsDeletion? deletion
    )
    {
        if (!_retiringSessions.TryRemove(retiring, out _))
        {
            return;
        }

        _ = _replacedSessions.TryRemove(key, out _);
        if (!evicted.Add(session))
        {
            return;
        }

        _logger.LogInformation(
            "Released sandbox session {SessionId} of owner {OwnerThreadId}",
            session.SessionId,
            key.OwnerThreadId
        );
        var claimed = deletion?.Claimed.Contains(retiring) == true;
        var eviction = Task.Run(() => EvictSessionStateAsync(session, removeSecret: !claimed), CancellationToken.None);
        evictions.Add((session.SessionId, eviction));
        if (claimed)
        {
            deletion!.SecretRemovals.Add((session.SessionId, RemoveSecretAfterEvictionAsync(session, eviction)));
        }
    }

    /// <summary>
    /// Removes the webhook secret of <paramref name="session"/> once <paramref name="eviction"/> ends, either way: the
    /// session is unreachable by then, and its secret must not outlive it.
    /// </summary>
    private async Task RemoveSecretAfterEvictionAsync(SandboxSession session, Task eviction)
    {
        await eviction.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await RemoveSessionSecretAsync(session).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits, under no token, for every cleanup in <paramref name="evictions"/> to finish, on a normal and an
    /// exceptional exit alike. On a normal exit (<paramref name="rethrowFirstFault"/>) the first cleanup fault is
    /// rethrown and any later one logged. On an exceptional exit (a cancellation or a DELETE fault) every cleanup
    /// fault is logged, so the exception already leaving is the one the caller sees.
    /// </summary>
    private async Task JoinEvictionsAsync(List<(string SessionId, Task Eviction)> evictions, bool rethrowFirstFault)
    {
        try
        {
            await Task.WhenAll(evictions.Select(entry => entry.Eviction)).ConfigureAwait(false);
            return;
        }
        catch
        {
            // Every fault is read below, not only the first WhenAll rethrows.
        }

        // EvictSessionStateAsync is async, so a fault holds exactly the exception it threw.
        var faults = evictions
            .Where(entry => entry.Eviction.IsFaulted)
            .Select(entry => (entry.SessionId, Fault: entry.Eviction.Exception!.InnerExceptions[0]))
            .ToList();
        for (var i = rethrowFirstFault ? 1 : 0; i < faults.Count; i++)
        {
            _logger.LogWarning(
                faults[i].Fault,
                "Clearing the local state of released sandbox session {SessionId} failed",
                faults[i].SessionId
            );
        }

        if (rethrowFirstFault && faults.Count > 0)
        {
            ExceptionDispatchInfo.Throw(faults[0].Fault);
        }
    }

    /// <summary>How many slots of <paramref name="ownerThreadId"/> are retiring: out of use, awaiting a DELETE.</summary>
    internal int RetiringSlotCountForTest(string ownerThreadId) =>
        _retiringSessions.Count(entry =>
            string.Equals(entry.Value.OwnerThreadId, ownerThreadId, StringComparison.Ordinal)
        );

    /// <summary>The creation task of each retiring slot of <paramref name="ownerThreadId"/>, so a test can see what
    /// waits on one still being created.</summary>
    internal IReadOnlyList<Task<SandboxSession>> RetiringSlotTasksForTest(string ownerThreadId) =>
        [
            .. _retiringSessions
                .Where(entry => string.Equals(entry.Value.OwnerThreadId, ownerThreadId, StringComparison.Ordinal))
                .Select(entry => entry.Key.Value),
        ];

    /// <summary>
    /// Sends the DELETE of <paramref name="session"/> for a retiring slot. Returns the refusal when the gateway refuses
    /// (a <c>404</c> counts as gone).
    /// </summary>
    private async Task<SandboxException?> TryDeleteRetiringSandboxAsync(SandboxSession session, string? ownerThreadId)
    {
        // Pinned for the DELETE: a liveness eviction of this session meanwhile (a refresh that read its 404) drops
        // the session's own refcount, and the last one disposes the client, cancelling the DELETE in flight.
        var credential = CredentialFor(session.SessionId);
        var client = AcquireClientForSession(credential);
        try
        {
            await client.DeleteAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (SandboxException ex) when (ex.StatusCode == 404)
        {
            // Already gone (deleted elsewhere, expired, or purged).
            return null;
        }
        catch (SandboxException ex)
        {
            _logger.LogWarning(
                "Sandbox release returned {StatusCode} for session {SessionId} of owner {OwnerThreadId}; it stays "
                    + "tracked for a retry",
                ex.StatusCode,
                session.SessionId,
                ownerThreadId
            );
            return ex;
        }
        finally
        {
            DecrementSessionRefAndMaybeDispose(credential);
        }
    }

    private async Task<SandboxSession> GetOrCreateAfterOwnerFenceAsync(
        Task fence,
        WorkspaceRef workspaceRef,
        CancellationToken ct,
        SandboxCredential? credential
    )
    {
        try
        {
            await fence.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A failed release committed nothing: the owner's sandbox is created from what was there before.
        }

        return await GetOrCreateSessionAsync(workspaceRef, ct, credential).ConfigureAwait(false);
    }

    private void ForgetOwnerRelease(string threadId, Task finished)
    {
        // Observed here, so a release nobody waits for any more (a cancelled caller) is not an unobserved fault.
        _ = finished.Exception;
        lock (_ownerReleaseLock)
        {
            if (_ownerReleaseTails.TryGetValue(threadId, out var tail) && ReferenceEquals(tail, finished))
            {
                _ = _ownerReleaseTails.Remove(threadId);
            }
        }

        _ = _ownerFences.TryRemove(new KeyValuePair<string, Task>(threadId, finished));
        _ = _ownersBeingDeleted.TryRemove(new KeyValuePair<string, Task>(threadId, finished));
    }
}
