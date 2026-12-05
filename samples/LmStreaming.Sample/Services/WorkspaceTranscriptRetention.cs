using System.Globalization;
using System.Threading.Channels;
using AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;
using AchieveAi.LmDotnetTools.Sandbox;

namespace LmStreaming.Sample.Services;

/// <summary>
///     Deletes a workspace's mirrored transcripts (ADR <c>0011-workspace-transcript-files</c>) once a
///     conversation has written nothing to them for the retention period. Off unless
///     <see cref="RetentionDaysKey"/> is set: a host that does not set it keeps every transcript forever, as
///     ADR 0011 decided. See ADR <c>0021-transcript-retention-is-opt-in</c>.
/// </summary>
/// <remarks>
///     <para>
///     <b>A conversation's files go together.</b> One conversation owns up to three top-level entries —
///     <c>{leaf}.jsonl</c>, <c>{leaf}_agents/</c> and <c>{leaf}_blobs/</c> — and a retitle leaves the old
///     <c>_blobs</c> directory under the old leaf, because lines already written name it. Every one of those
///     names ends in the conversation's short thread id, so the sweep groups by that id and deletes a group
///     only when NOTHING in it changed within the period. Deleting file by file would remove a sidecar a
///     still-growing transcript references.
///     </para>
///     <para>
///     <b>It never runs on the flush path.</b> Every conversation's flush shares one drain loop, and the
///     first sweep of a full workspace deletes tens of thousands of files. The writer only calls
///     <see cref="Note"/>, which records the workspace and returns; one background loop here sweeps each
///     workspace at most once per <see cref="SweepInterval"/>, deleting at most
///     <see cref="DefaultGroupsPerCall"/> conversations per workspace command.
///     </para>
///     <para>
///     <b>The script is fixed text with positional parameters, as the writer's are</b>, and it deletes only
///     the exact top-level names it listed with the writer's shape (<c>[a-z0-9-]</c>, then the short id and a
///     writer suffix). The directory is the writer's own, so the shape stands in for ownership: a foreign
///     name of the same shape would be treated as a conversation. It refuses a redirected directory: after <c>cd -P</c> the
///     physical working directory must be the workspace root's own <c>.conversations</c>, and every later
///     step is relative to that directory, so swapping the name for a link afterwards changes nothing.
///     <c>rm -rf</c> removes a symlink or a hard link's name; it never follows one. Both listings must
///     succeed before anything is deleted, because a fresh file a failed listing missed would make its whole
///     conversation look stale. The freshness listing skips dot-names, so <c>.tmp</c> parts the writer
///     renames away mid-listing cannot fail it.
///     </para>
///     <para>
///     <b>Each conversation is checked again just before it is removed</b>, so one that resumed while a
///     large first sweep ran is kept. A write landing between that check and the removal is still lost;
///     the accepted gap below covers it.
///     </para>
///     <para>
///     <b>Accepted gap:</b> a conversation idle for longer than the period loses its files. If it then
///     resumes, a writer still in memory starts a new file with only what follows; a cold one rewrites the
///     whole history from the store. The store keeps every row either way.
///     </para>
/// </remarks>
public sealed class WorkspaceTranscriptRetention : IDisposable
{
    /// <summary>Configuration key: days without a write after which a conversation's transcripts go.</summary>
    public const string RetentionDaysKey = "TranscriptMirror:RetentionDays";

    /// <summary>Conversations one sweep command deletes at most; the sweep repeats until none are left.</summary>
    public const int DefaultGroupsPerCall = 200;

    /// <summary>How long a workspace waits after a sweep before the next one.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromDays(1);

    /// <summary>How long a workspace waits after a failed sweep before the next attempt.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);

    /// <summary>A bound on one sweep, so a script that never reports progress cannot loop forever.</summary>
    private const int MaxCallsPerSweep = 1000;

    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     <c>$1</c> transcript directory, <c>$2</c> retention days, <c>$3</c> most conversations to delete.
    ///     Prints <c>stale=N deleted=M</c>. Exits 71 when the directory resolves elsewhere, 73 when a listing
    ///     fails, and 70 or 72 on any other failure; stderr names the cause. Built from concatenated literals
    ///     so the line endings are LF however this file is checked out, for the same reason as the writer's
    ///     scripts.
    /// </summary>
    private static readonly string SweepScript =
        "set -f\n"
        + "root=$(pwd -P) || exit 70\n"
        + "[ -e \"$1\" ] || [ -L \"$1\" ] || { echo 'stale=0 deleted=0'; exit 0; }\n"
        + "{ [ -d \"$1\" ] && [ ! -L \"$1\" ]; } || exit 71\n"
        + "cd -P -- \"$1\" || exit 70\n"
        + "[ \"$(pwd -P)\" = \"$root/$1\" ] || exit 71\n"
        + "all=$(find . -mindepth 1 -maxdepth 1 -print) || exit 73\n"
        + "fresh=$(find . -mindepth 1 -maxdepth 2 -path './.*' -prune -o -mtime -\"$2\" -print) || exit 73\n"
        + "{ printf '%s\\n' \"$all\" | sed 's/^/A /'; printf '%s\\n' \"$fresh\" | sed 's/^/F /'; } |\n"
        + "awk -v max=\"$3\" '\n"
        + "function key(top,  s, n) {\n"
        + "  if (top !~ /^[a-z0-9-]+(\\.jsonl|_agents|_blobs)$/) return \"\"\n"
        + "  s = top; sub(/(\\.jsonl|_agents|_blobs)$/, \"\", s); n = length(s)\n"
        + "  if (n < 10 || (n > 10 && substr(s, n - 10, 1) != \"-\")) return \"\"\n"
        + "  s = substr(s, n - 9)\n"
        + "  if (s !~ /^[a-z2-7]+$/) return \"\"\n"
        + "  return s\n"
        + "}\n"
        + "!/^[AF] \\.\\// { next }\n"
        + "{ top = substr($0, 5); sub(/\\/.*/, \"\", top); k = key(top)\n"
        + "  if (k == \"\") next\n"
        + "  if (substr($0, 1, 1) == \"F\") fresh[k] = 1; else names[k] = names[k] \" ./\" top }\n"
        + "END { n = 0; for (k in names) if (!(k in fresh)) stale[++n] = k\n"
        + "  print n; for (i = 1; i <= n && i <= max; i++) print names[stale[i]] }' |\n"
        + "{ read -r stale || exit 72\n"
        + "  deleted=0\n"
        + "  while read -r names; do\n"
        + "    recent=$(find $names -maxdepth 1 -mtime -\"$2\" -print) || continue\n"
        + "    [ -z \"$recent\" ] || continue\n"
        + "    rm -rf -- $names || exit 72\n"
        + "    deleted=$((deleted + 1))\n"
        + "  done\n"
        + "  echo \"stale=$stale deleted=$deleted\"; }\n";

    private readonly IWorkspaceFileBrowser _fileBrowser;
    private readonly string _retentionDays;
    private readonly string _groupsPerCall;
    private readonly TimeProvider _time;
    private readonly ILogger<WorkspaceTranscriptRetention> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _nextSweep = new(StringComparer.Ordinal);
    private readonly Channel<(string WorkspaceId, string SessionId)> _queue = Channel.CreateUnbounded<(string, string)>(
        new UnboundedChannelOptions { SingleReader = true }
    );
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _loop;
    private bool _disposed;
    private int _completedSweeps;

    /// <summary>Creates the retention sweeper and starts its background loop.</summary>
    /// <param name="fileBrowser">The sandbox seam the sweep script runs through.</param>
    /// <param name="retentionDays">Days without a write after which a conversation's files are deleted.</param>
    /// <param name="logger">Every failure reports here; nothing is thrown to a caller.</param>
    /// <param name="time">Overrides <see cref="TimeProvider.System"/>.</param>
    /// <param name="groupsPerCall">Overrides <see cref="DefaultGroupsPerCall"/>.</param>
    public WorkspaceTranscriptRetention(
        IWorkspaceFileBrowser fileBrowser,
        int retentionDays,
        ILogger<WorkspaceTranscriptRetention> logger,
        TimeProvider? time = null,
        int groupsPerCall = DefaultGroupsPerCall
    )
    {
        ArgumentNullException.ThrowIfNull(fileBrowser);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retentionDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(groupsPerCall);

        _fileBrowser = fileBrowser;
        _retentionDays = retentionDays.ToString(CultureInfo.InvariantCulture);
        _groupsPerCall = groupsPerCall.ToString(CultureInfo.InvariantCulture);
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>
    ///     Sweeps the loop has finished, its next due time already recorded. A test seam: it is the only
    ///     point after which a later <see cref="Note"/> is certain to see this sweep's outcome.
    /// </summary>
    internal int CompletedSweeps => Volatile.Read(ref _completedSweeps);

    /// <summary>
    ///     Records that a flush reached <paramref name="workspaceId"/> through <paramref name="sessionId"/>,
    ///     and queues a sweep when that workspace is due. Cheap and non-blocking: called on the flush path.
    /// </summary>
    public void Note(string workspaceId, string sessionId)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_disposed || (_nextSweep.TryGetValue(workspaceId, out var due) && now < due))
            {
                return;
            }

            _nextSweep[workspaceId] = now + SweepInterval;
        }

        _ = _queue.Writer.TryWrite((workspaceId, sessionId));
    }

    /// <summary>
    ///     Deletes every stale conversation in the session's workspace, in bounded batches. Returns how many
    ///     were deleted, or null when a command failed; what was deleted before the failure stays deleted.
    /// </summary>
    internal async Task<int?> SweepAsync(string sessionId, CancellationToken ct)
    {
        var deleted = 0;
        for (var call = 0; call < MaxCallsPerSweep; call++)
        {
            SandboxCommandResult result;
            try
            {
                result = await _fileBrowser
                    .ExecuteWorkspaceCommandAsync(
                        sessionId,
                        new SandboxCommand([
                            "sh",
                            "-c",
                            SweepScript,
                            "sh",
                            ConversationTranscriptWriter.TranscriptDirectory,
                            _retentionDays,
                            _groupsPerCall,
                        ]),
                        ct
                    )
                    .ConfigureAwait(false);
            }
            catch (SandboxException ex)
            {
                _logger.LogWarning(ex, "Transcript retention sweep failed for session {SessionId}", sessionId);
                return null;
            }

            if (result.ExitCode != 0 || !TryParse(result.StandardOutput, out var stale, out var removed))
            {
                _logger.LogWarning(
                    "Transcript retention sweep for session {SessionId} exited {ExitCode}; nothing more deleted: {Error}",
                    sessionId,
                    result.ExitCode,
                    result.StandardError
                );
                return null;
            }

            deleted += removed;
            if (removed == 0 || removed >= stale)
            {
                if (deleted > 0)
                {
                    _logger.LogInformation(
                        "Transcript retention deleted {Deleted} idle conversations in session {SessionId}",
                        deleted,
                        sessionId
                    );
                }

                return deleted;
            }
        }

        _logger.LogWarning(
            "Transcript retention stopped after {Calls} commands in session {SessionId}",
            MaxCallsPerSweep,
            sessionId
        );
        return deleted;
    }

    /// <summary>Stops the loop, waiting briefly for a sweep already in flight.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _ = _queue.Writer.TryComplete();
        try
        {
            _shutdown.Cancel();
        }
        catch (Exception)
        {
            // Cancel() surfaces exceptions from downstream registrations; teardown proceeds regardless.
        }

        var finished = true;
        try
        {
            finished = _loop.Wait(ShutdownWait);
        }
        catch (Exception)
        {
            // A faulted or cancelled loop is a finished loop.
        }

        if (finished)
        {
            // Only once nothing can still hold the token; see TranscriptFlushScheduler.Dispose.
            _shutdown.Dispose();
        }
    }

    private async Task RunAsync()
    {
        // Captured once: Dispose() disposes the source only after this loop has finished.
        var ct = _shutdown.Token;
        try
        {
            await foreach (var (workspaceId, sessionId) in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var startedAt = _time.GetUtcNow();
                int? deleted;
                try
                {
                    deleted = await SweepAsync(sessionId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Transcript retention sweep faulted for workspace {WorkspaceId}",
                        workspaceId
                    );
                    deleted = null;
                }

                if (deleted is null)
                {
                    lock (_gate)
                    {
                        _nextSweep[workspaceId] = startedAt + RetryInterval;
                    }
                }

                _ = Interlocked.Increment(ref _completedSweeps);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown.
        }
    }

    private static bool TryParse(string output, out int stale, out int deleted)
    {
        stale = 0;
        deleted = 0;
        var parts = output.Trim().Split(' ');
        return parts.Length == 2
            && parts[0].StartsWith("stale=", StringComparison.Ordinal)
            && parts[1].StartsWith("deleted=", StringComparison.Ordinal)
            && int.TryParse(parts[0]["stale=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out stale)
            && int.TryParse(
                parts[1]["deleted=".Length..],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out deleted
            );
    }
}
