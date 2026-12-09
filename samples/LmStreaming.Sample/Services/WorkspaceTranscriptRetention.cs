using System.Globalization;
using System.Threading.Channels;
using AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;
using AchieveAi.LmDotnetTools.Sandbox;

namespace LmStreaming.Sample.Services;

/// <summary>
///     Deletes a workspace's mirrored transcripts (ADR <c>0011-workspace-transcript-files</c>) once a
///     conversation has written nothing to them for the retention period. Off unless
///     <see cref="RetentionDaysKey"/> is a positive whole number of days: a host that leaves it unset, sets it
///     to zero or sets it to anything else (a negative number, a word) keeps every transcript forever, as that
///     ADR decided. See ADR <c>0021-transcript-retention-is-opt-in</c>, and ADR
///     <c>0022-transcript-retention-resumes-where-it-stopped</c> for where each sweep starts.
/// </summary>
/// <remarks>
///     <para>
///     <b>A conversation's files go together.</b> One conversation owns up to three kinds of top-level
///     entry — <c>{leaf}.jsonl</c>, <c>{leaf}_agents/</c> and <c>{leaf}_blobs/</c> — and a retitle leaves the
///     old <c>_blobs</c> directory under the old leaf, because lines already written name it. Every one of
///     those names ends in the conversation's short thread id, so the sweep groups by that id and deletes a
///     group only when NOTHING in it changed within the period. Deleting file by file would remove a sidecar
///     a still-growing transcript references. The writer's other names, <c>.gitignore</c> and the <c>.tmp/</c>
///     staging directory, carry no short id and are never touched.
///     </para>
///     <para>
///     <b>Only files and links say when a conversation was last written.</b> Freshness reads the mtime of
///     every non-directory entry at most two levels down (the transcript, each sub-agent file, each sidecar,
///     each link itself), never a directory's. A directory's mtime moves when anything inside it is created
///     or removed, so a removal that failed half way would otherwise make its leftovers look fresh for
///     another whole period.
///     </para>
///     <para>
///     <b>It never runs on the flush path.</b> Every conversation's flush shares one drain loop, and the
///     first sweep of a full workspace deletes tens of thousands of files. The writer only calls
///     <see cref="Note"/>, after a transcript splice has committed; that records the workspace and returns.
///     One background loop here sweeps the workspaces it was told about, deleting at most
///     <see cref="DefaultGroupsPerCall"/> conversations per workspace command. A workspace whose sweep is
///     queued or running is not queued again. Its next sweep is due <see cref="SweepInterval"/> after that
///     sweep finished, or <see cref="RetryInterval"/> after if it failed. Both are elapsed time
///     (<see cref="TimeProvider.GetTimestamp"/>), so a step of the wall clock moves neither.
///     </para>
///     <para>
///     <b>The script is fixed text with positional parameters, as the writer's are</b>, and it deletes only
///     the exact top-level names it listed in the writer's own grammar: an optional slug of
///     <c>[a-z0-9]</c> runs joined by single hyphens, at most 80 characters, then a hyphen when there is a
///     slug, the ten-character short id and a suffix. The suffix must match the entry's type: a
///     <c>.jsonl</c> is a regular file or a link, an <c>_agents</c> or <c>_blobs</c> a directory or a link.
///     The listing only ever sees names made of <c>[a-z0-9_.-]</c>, so a name holding a newline cannot be
///     split into a second record. The directory is the writer's own, so the grammar stands in for
///     ownership: a foreign name in the same grammar would be treated as a conversation. It refuses a
///     redirected directory: after <c>cd -P</c> the physical working directory must be the workspace root's
///     own <c>.conversations</c> (compared with any trailing newline intact), and every later step is relative
///     to that directory, so swapping the name for a link afterwards changes nothing. Both listings must
///     succeed before anything is deleted, because a fresh file a failed listing missed would make its whole
///     conversation look stale.
///     The freshness listing skips dot-names, so a staged file the writer renames out of <c>.tmp/</c>
///     mid-listing cannot fail it.
///     </para>
///     <para>
///     <b>Each conversation is checked again just before it is removed</b>, against every entry that has
///     its short id at that moment, not only the names first listed: a first <c>_agents/</c> or a retitled
///     file created after the listings keeps the group too. That check runs in bounded <c>find</c> calls, and
///     only the names first listed are removed, in bounded <c>rm</c> calls, once every check call has passed.
///     Each of those names has its type checked once more first: a file or a link goes with <c>rm -f</c>,
///     which removes a link's own name and never follows it, and only a real directory named <c>_agents</c>
///     or <c>_blobs</c> goes with <c>rm -rf</c>. A name replaced by the wrong type since the listing, such as
///     a <c>.jsonl</c> that is now a directory, is kept. A write landing between these checks and the
///     removal is still not seen; the accepted gap below covers it.
///     </para>
///     <para>
///     <b>A replacement between the type check and <c>rm</c> stays at the writer's name.</b> In that window
///     a swap can only make <c>rm -f</c> unlink one entry that is not a directory (<c>rm -f</c> refuses a
///     directory, and the conversation then counts as failed), or make <c>rm -rf</c> remove a regular file,
///     a link's own name (<c>rm -rf</c> never follows a link operand) or a directory someone moved to that
///     name. Each of these sits at a name in the writer's grammar inside the writer's directory, which the
///     grammar already treats as the writer's own; nothing is reached through a link.
///     </para>
///     <para>
///     <b>Removal is best effort, and the sweep moves on.</b> A conversation whose check fails is kept. A
///     removal that fails part way can leave part of the group behind; what is left keeps its old file
///     times, so a later sweep finds it and tries again. Either way the conversation is counted and stepped
///     over, within the batch, across batches and across sweeps: each command takes the next conversations in
///     short-id order after the last short id a command reported, in this sweep or the workspace's last one,
///     and a command that reaches the last stale short id sends the next back to the first. So a
///     conversation that keeps failing is not tried ahead of the rest on every sweep. The sweep then reports
///     failure, so the workspace is retried after <see cref="RetryInterval"/>.
///     </para>
///     <para>
///     <b>Only a summary that is read moves it on.</b> The point the next command starts from moves only when
///     a command exits cleanly and its summary line is read. A command that fails, or whose output cannot be
///     read, leaves it where it was, so the next sweep tries the same batch again. Each sweep whose first
///     command returns a summary moves on by at least one batch, so every stale conversation is reached
///     within a bounded number of such sweeps. A workspace whose command keeps failing before its summary,
///     such as at a listing that cannot read an entry, makes no progress; each such sweep logs it.
///     </para>
///     <para>
///     <b>It stops at a command whose operation record release could not be confirmed.</b> The SDK releases
///     the gateway's record of each command once its output is read, and reports whether it did
///     (<see cref="SandboxCommandResult.OperationRecordReleased"/>). The gateway caps the records one session
///     holds (256 by default, each kept an hour once finished), and the sweep runs in a session the
///     conversation itself writes through, for up to <see cref="MaxCallsPerSweep"/> commands. A sweep ends as
///     failed at the first unconfirmed release, so it leaves at most one such record. That one record can
///     still take the session's last free slot: the check can only come after the command has taken it.
///     </para>
///     <para>
///     <b>Its state lives in this process.</b> The queue, the reservation of a workspace whose sweep is
///     queued or running, each workspace's next due time and each workspace's cursor (where its next sweep
///     starts) are kept in memory. A restart forgets all of it, so a workspace may be swept again at its first
///     committed splice after the restart, starting from the first short id.
///     </para>
///     <para>
///     <b>It stops when the host starts stopping.</b> The sweep's token is cancelled first, then intake closes:
///     from then on no further command starts and no sweep is queued, and the wait for the command in flight
///     is abandoned. What becomes of that command depends on the gateway. A gateway that outlives the host,
///     one this host found already running, runs it to its end, which removes at most one batch. A gateway
///     this host spawned (<c>SandboxGateway:AutoSpawn</c>) is stopped with the host and can end the batch part
///     way; what is left keeps its old file times, so a later sweep removes it.
///     </para>
///     <para>
///     <b>Accepted gap:</b> a conversation idle for longer than the period loses its files. If it then
///     resumes, its writer starts a new file. A writer that still holds its watermark, and finds that row in
///     the projection, puts only the rows after it there; if the projection no longer holds that row, it
///     starts at the first projected row, as a cold write does. The store keeps every row either way.
///     </para>
/// </remarks>
public sealed class WorkspaceTranscriptRetention : IDisposable
{
    /// <summary>
    ///     Configuration key: days without a write after which a conversation's transcripts go. Read once, at
    ///     startup; the sweeps' own state is per process (see the class remarks).
    /// </summary>
    public const string RetentionDaysKey = "TranscriptMirror:RetentionDays";

    /// <summary>
    ///     Conversations one sweep command deletes at most; the sweep repeats while more remain, up to
    ///     <see cref="MaxCallsPerSweep"/> commands.
    /// </summary>
    public const int DefaultGroupsPerCall = 200;

    /// <summary>How long a workspace waits after a sweep finishes before the next one.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromDays(1);

    /// <summary>How long a workspace waits after a failed sweep finishes before the next attempt.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);

    /// <summary>A bound on one sweep, so a script that never reports progress cannot loop forever.</summary>
    internal const int MaxCallsPerSweep = 1000;

    /// <summary>The cursor before the first command: sorts before every short id.</summary>
    private const string NoCursor = "-";

    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    /// <summary>The cooldown of a workspace whose sweep is queued or running: it never elapses.</summary>
    private static readonly Cooldown InFlight = new(0, TimeSpan.MaxValue);

    /// <summary>
    ///     <c>$1</c> transcript directory, <c>$2</c> retention days, <c>$3</c> most conversations to try,
    ///     <c>$4</c> the last short id an earlier command tried (<c>-</c> for none). Prints
    ///     <c>stale=N deleted=M failed=F last=K</c>: N stale conversations after the cursor, M of them that had
    ///     names removed and F whose check or removal failed in this command, K the last short id it tried. A
    ///     conversation that turned fresh, or had nothing of the expected types left, is neither. Exits 71
    ///     when the directory resolves elsewhere, 73 when a listing fails, 72 when the selection breaks, and 70
    ///     on any other failure. Built from concatenated literals so the line endings are LF however this file
    ///     is checked out, for the same reason as the writer's scripts.
    /// </summary>
    /// <remarks>
    ///     The selection marks the end of each stage's output (<c>~</c>, then <c>end</c>) because "no stale
    ///     conversations" is a legal answer: without the marks an <c>awk</c> that died would read as one.
    ///     The recheck globs the group's current names (<c>set +f</c> for that one line), which costs one
    ///     directory read in the shell instead of a <c>find</c> over the whole directory per conversation;
    ///     a pattern that matches nothing stays literal, holds <c>*</c>, and so fails the alphabet test.
    ///     <para>
    ///     Both the recheck and the removal take a conversation's names 64 at a time through <c>xargs</c>, so
    ///     a conversation retitled thousands of times cannot exceed the argument limit. <c>xargs</c> runs
    ///     every chunk and exits nonzero if any of them failed, and the recheck finishes all its chunks
    ///     before the first <c>rm</c>. The names reach <c>xargs</c> safely: each is <c>./</c> followed by
    ///     <c>[a-z0-9_.-]</c> only, with no quote, backslash or blank for it to interpret.
    ///     </para>
    ///     <para>
    ///     The removal makes two passes over the listed names, sorting them by their type at that moment:
    ///     files and links (tested with <c>-L</c> first, so a link is never taken for its target) to
    ///     <c>rm -f</c>, then real directories to <c>rm -rf</c>; a name whose type no longer matches its suffix
    ///     goes to neither. Each pass lists its names in one command substitution, which reports back to the
    ///     main shell as a pipeline's loop cannot, and runs <c>rm</c> only when that list is not empty. It is
    ///     one capture, not a variable grown name by name, whose repeated copying would grow with the square of
    ///     a conversation's names. A conversation counts as deleted only when a pass handed <c>rm</c> one of
    ///     its names and every <c>rm</c> call succeeded. One with neither kind left counts as neither deleted
    ///     nor failed, however its names changed type since the listings: no <c>rm</c> runs without a name,
    ///     so none can succeed with nothing removed.
    ///     </para>
    /// </remarks>
    private static readonly string SweepScript =
        "set -f\n"
        + "LC_ALL=C\n"
        + "export LC_ALL\n"
        + "root=$(pwd -P && printf x) || exit 70\n"
        + "root=${root%?x}\n"
        + "[ -e \"$1\" ] || [ -L \"$1\" ] || { echo 'stale=0 deleted=0 failed=0 last=-'; exit 0; }\n"
        + "{ [ -d \"$1\" ] && [ ! -L \"$1\" ]; } || exit 71\n"
        + "cd -P -- \"$1\" || exit 70\n"
        + "here=$(pwd -P && printf x) || exit 70\n"
        + "[ \"${here%?x}\" = \"$root/$1\" ] || exit 71\n"
        + "all=$(find . -mindepth 1 -maxdepth 1 ! -name '*[!a-z0-9_.-]*' \\( -name '*.jsonl' \\( -type f -o -type l \\)"
        + " -o \\( -name '*_agents' -o -name '*_blobs' \\) \\( -type d -o -type l \\) \\) -print) || exit 73\n"
        + "fresh=$(find . -mindepth 1 -maxdepth 2 ! -path './*/*' \\( -name '.*' -o -name '*[!a-z0-9_.-]*'"
        + " -o ! \\( -name '*.jsonl' -o -name '*_agents' -o -name '*_blobs' \\) \\) -prune"
        + " -o ! -type d -mtime -\"$2\" -print) || exit 73\n"
        + "{ printf '%s\\n' \"$all\" | sed 's/^/A /'; printf '%s\\n' \"$fresh\" | sed 's/^/F /'; } |\n"
        + "awk '\n"
        + "function key(top,  s, n) {\n"
        + "  if (top !~ /^[a-z0-9][a-z0-9-]*(\\.jsonl|_agents|_blobs)$/) return \"\"\n"
        + "  s = top; sub(/(\\.jsonl|_agents|_blobs)$/, \"\", s); n = length(s)\n"
        + "  if (n != 10 && (n < 12 || n > 91 || substr(s, n - 10, 1) != \"-\""
        + " || substr(s, 1, n - 11) !~ /^[a-z0-9]+(-[a-z0-9]+)*$/)) return \"\"\n"
        + "  s = substr(s, n - 9)\n"
        + "  if (s !~ /^[a-z2-7]+$/) return \"\"\n"
        + "  return s\n"
        + "}\n"
        + "!/^[AF] \\.\\// { next }\n"
        + "{ top = substr($0, 5); sub(/\\/.*/, \"\", top); k = key(top)\n"
        + "  if (k == \"\") next\n"
        + "  if (substr($0, 1, 1) == \"F\") fresh[k] = 1; else if (substr($0, 5) == top) names[k] = names[k] \" ./\" top }\n"
        + "END { for (k in names) if (!(k in fresh)) print k names[k]; print \"~\" }' |\n"
        + "sort |\n"
        + "awk -v cur=\"$4\" -v max=\"$3\" '\n"
        + "$0 == \"~\" { ok = 1; next }\n"
        + "($1 \"\") > (cur \"\") { n++; if (n <= max) sel[n] = $0 }\n"
        + "END { if (!ok) exit 1; print n + 0; for (i = 1; i <= n && i <= max; i++) print sel[i]; print \"end\" }' |\n"
        + "{ read -r stale || exit 72\n"
        + "  deleted=0 failed=0 last=- end=\n"
        + "  while read -r k names; do\n"
        + "    [ \"$k\" != end ] || { end=1; break; }\n"
        + "    last=$k now=\n"
        + "    set +f\n"
        + "    for e in ./*\"$k\"[._]*; do\n"
        + "      case $e in ./*[!a-z0-9_.-]*) ;; *\"$k\".jsonl | *\"$k\"_agents | *\"$k\"_blobs) now=\"$now $e\" ;; esac\n"
        + "    done\n"
        + "    set -f\n"
        + "    [ -n \"$now\" ] || continue\n"
        + "    recent=$(printf '%s\\n' $now | xargs -n 64 sh -c 'find \"$@\" -maxdepth 1 ! -type d -mtime -\"$0\" -print' \"$2\")"
        + " || { failed=$((failed + 1)); continue; }\n"
        + "    [ -z \"$recent\" ] || continue\n"
        + "    ok=1 took=\n"
        + "    some=$(for e in $names; do\n"
        + "      if [ -L \"$e\" ]; then printf '%s\\n' \"$e\"\n"
        + "      elif [ -f \"$e\" ]; then case $e in *.jsonl) printf '%s\\n' \"$e\" ;; esac; fi\n"
        + "    done)\n"
        + "    if [ -n \"$some\" ]; then took=1; printf '%s\\n' \"$some\" | xargs -n 64 rm -f -- || ok=; fi\n"
        + "    some=$(for e in $names; do\n"
        + "      if [ ! -L \"$e\" ] && [ -d \"$e\" ]; then case $e in *_agents | *_blobs) printf '%s\\n' \"$e\" ;; esac; fi\n"
        + "    done)\n"
        + "    if [ -n \"$some\" ]; then took=1; printf '%s\\n' \"$some\" | xargs -n 64 rm -rf -- || ok=; fi\n"
        + "    if [ -z \"$ok\" ]; then failed=$((failed + 1)); elif [ -n \"$took\" ]; then deleted=$((deleted + 1)); fi\n"
        + "  done\n"
        + "  [ -n \"$end\" ] || exit 72\n"
        + "  echo \"stale=$stale deleted=$deleted failed=$failed last=$last\"; }\n";

    private readonly IWorkspaceFileBrowser _fileBrowser;
    private readonly string _retentionDays;
    private readonly int _groupsPerCall;
    private readonly TimeProvider _time;
    private readonly ILogger<WorkspaceTranscriptRetention> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, Cooldown> _nextSweep = new(StringComparer.Ordinal);

    /// <summary>Per workspace, the last short id a sweep command tried; see <see cref="SweepAsync"/>.</summary>
    private readonly Dictionary<string, string> _cursors = new(StringComparer.Ordinal);

    private readonly Channel<(string WorkspaceId, string SessionId)> _queue = Channel.CreateUnbounded<(string, string)>(
        new UnboundedChannelOptions { SingleReader = true }
    );
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _loop;
    private readonly CancellationTokenRegistration _onHostStopping;
    private bool _stopped;
    private bool _disposed;
    private int _completedSweeps;

    /// <summary>Creates the retention sweeper and starts its background loop.</summary>
    /// <param name="fileBrowser">The sandbox seam the sweep script runs through.</param>
    /// <param name="retentionDays">Days without a write after which a conversation's files are deleted.</param>
    /// <param name="logger">Every failure reports here; nothing is thrown to a caller.</param>
    /// <param name="time">Overrides <see cref="TimeProvider.System"/>.</param>
    /// <param name="groupsPerCall">Overrides <see cref="DefaultGroupsPerCall"/>.</param>
    /// <param name="hostStopping">
    ///     Cancelled when the host starts stopping (<c>IHostApplicationLifetime.ApplicationStopping</c>): from
    ///     then on no sweep is queued and no further command starts. <see cref="Dispose"/> does the same.
    /// </param>
    public WorkspaceTranscriptRetention(
        IWorkspaceFileBrowser fileBrowser,
        int retentionDays,
        ILogger<WorkspaceTranscriptRetention> logger,
        TimeProvider? time = null,
        int groupsPerCall = DefaultGroupsPerCall,
        CancellationToken hostStopping = default
    )
    {
        ArgumentNullException.ThrowIfNull(fileBrowser);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retentionDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(groupsPerCall);

        _fileBrowser = fileBrowser;
        RetentionDays = retentionDays;
        _retentionDays = retentionDays.ToString(CultureInfo.InvariantCulture);
        _groupsPerCall = groupsPerCall;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _loop = Task.Run(RunAsync);
        _onHostStopping = hostStopping.Register(Stop);
    }

    /// <summary>The configured period, in days.</summary>
    internal int RetentionDays { get; }

    /// <summary>The background loop. A test seam: it ends once the host starts stopping, or on dispose.</summary>
    internal Task Loop => _loop;

    /// <summary>
    ///     True once intake has closed: the host started stopping, or this was disposed. By then the sweep's
    ///     token is already cancelled (see <see cref="Stop"/>). A test seam: the host runs its stopping callbacks
    ///     inside <c>StopApplication</c>, so this is true when that call returns.
    /// </summary>
    internal bool IsStopped
    {
        get
        {
            lock (_gate)
            {
                return _stopped;
            }
        }
    }

    /// <summary>
    ///     Sweeps the loop has finished, its next due time already recorded. A test seam: it is the only
    ///     point after which a later <see cref="Note"/> is certain to see this sweep's outcome.
    /// </summary>
    internal int CompletedSweeps => Volatile.Read(ref _completedSweeps);

    /// <summary>
    ///     Reads a raw <see cref="RetentionDaysKey"/> value without throwing. False means a value was set but
    ///     is not a whole number of days from 0 to <see cref="int.MaxValue"/>, or holds a control character,
    ///     so the host should warn; either way <paramref name="days"/> is the period to use, and zero means
    ///     retention is off (unset, zero or invalid).
    /// </summary>
    public static bool TryParseRetentionDays(string? raw, out int days)
    {
        days = 0;
        if (raw is null)
        {
            return true;
        }

        // int.TryParse reads "14\0" as 14 (it ignores trailing NULs) and skips a tab or a newline around the
        // digits; a value carrying any control character was not written as a number of days.
        if (
            raw.Any(char.IsControl)
            || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 0
        )
        {
            return false;
        }

        days = parsed;
        return true;
    }

    /// <summary>
    ///     Records that a transcript splice committed in <paramref name="workspaceId"/> through
    ///     <paramref name="sessionId"/>, and queues a sweep when that workspace is due and none is queued or
    ///     running for it. Cheap and non-blocking: called on the flush path.
    /// </summary>
    public void Note(string workspaceId, string sessionId)
    {
        lock (_gate)
        {
            if (
                _stopped
                || (
                    _nextSweep.TryGetValue(workspaceId, out var cooldown)
                    && _time.GetElapsedTime(cooldown.Since) < cooldown.Wait
                )
            )
            {
                return;
            }

            // Reserved until the sweep finishes, when RunAsync records the real due time.
            _nextSweep[workspaceId] = InFlight;
        }

        _ = _queue.Writer.TryWrite((workspaceId, sessionId));
    }

    /// <summary>
    ///     Deletes the stale conversations in the workspace, through the session, in bounded batches, until
    ///     none is left after the last one tried or <see cref="MaxCallsPerSweep"/> commands have run. Returns
    ///     how many were deleted, or null when a command failed, left its operation record unreleased, or could
    ///     not check or remove a conversation; what was deleted stays deleted either way.
    /// </summary>
    /// <remarks>
    ///     It starts after the last short id a command reported for the workspace, in an earlier sweep or this
    ///     one, and a command that reaches the last stale short id sends the next one, in this sweep or a later
    ///     one, back to the first. Only a summary that is read moves that point. So after a sweep that stopped
    ///     at an unconfirmed release or the command cap, the next resumes after the last batch it read; after
    ///     one that stopped at a failed command or at output it could not read, the next tries that batch
    ///     again. Conversations that keep failing are not tried ahead of the rest on every sweep.
    /// </remarks>
    internal async Task<int?> SweepAsync(string workspaceId, string sessionId, CancellationToken ct)
    {
        var deleted = 0;
        var failed = 0;
        string cursor;
        lock (_gate)
        {
            cursor = _cursors.GetValueOrDefault(workspaceId, NoCursor);
        }

        var finished = false;
        for (var call = 0; call < MaxCallsPerSweep && !finished; call++)
        {
            // The host may have started stopping during the last command: start no other.
            ct.ThrowIfCancellationRequested();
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
                            _groupsPerCall.ToString(CultureInfo.InvariantCulture),
                            cursor,
                        ]),
                        ct
                    )
                    .ConfigureAwait(false);
            }
            catch (SandboxException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Transcript retention sweep failed for session {SessionId} after deleting {Deleted} idle conversations",
                    sessionId,
                    deleted
                );
                return null;
            }

            // The script's stderr is deliberately not logged: it names files, and file names come from titles.
            if (result.ExitCode != 0)
            {
                _logger.LogWarning(
                    "Transcript retention sweep for session {SessionId} failed at its {Stage} step (exit {ExitCode}) "
                        + "after deleting {Deleted} idle conversations",
                    sessionId,
                    StageOf(result.ExitCode),
                    result.ExitCode,
                    deleted
                );
                return null;
            }

            if (!TryParse(result.StandardOutput, cursor, _groupsPerCall, out var batch))
            {
                _logger.LogWarning(
                    "Transcript retention sweep for session {SessionId} exited 0 but its output could not be read "
                        + "after deleting {Deleted} idle conversations",
                    sessionId,
                    deleted
                );
                return null;
            }

            deleted += batch.Deleted;
            failed += batch.Failed;
            finished = batch.Stale <= _groupsPerCall;

            // Recorded as soon as it moves, so every way this sweep can end leaves the next one here. Past the
            // last stale short id, the next command, in this sweep or a later one, starts again at the first.
            cursor = finished ? NoCursor : batch.Last;
            lock (_gate)
            {
                _cursors[workspaceId] = cursor;
            }

            // An unreleased record holds one of the session's capped slots for an hour; see the class remarks.
            if (!result.OperationRecordReleased)
            {
                _logger.LogWarning(
                    "Transcript retention sweep for session {SessionId} stopped because a command's operation record "
                        + "release could not be confirmed, after deleting {Deleted} idle conversations",
                    sessionId,
                    deleted
                );
                return null;
            }
        }

        if (!finished)
        {
            _logger.LogWarning(
                "Transcript retention stopped after {Calls} commands in session {SessionId}; the rest waits for the next sweep",
                MaxCallsPerSweep,
                sessionId
            );
        }

        if (failed > 0)
        {
            _logger.LogWarning(
                "Transcript retention deleted {Deleted} idle conversations in session {SessionId} but could not check "
                    + "or remove {Failed}",
                deleted,
                sessionId,
                failed
            );
            return null;
        }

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

        // Waits for a Stop the host is running right now, so it cannot use _shutdown after the dispose below.
        _onHostStopping.Dispose();
        Stop();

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

    /// <summary>
    ///     Cancels the sweep in flight, then closes intake, so no command starts and no sweep is queued after
    ///     this. Runs when the host starts stopping and from <see cref="Dispose"/>; a second call changes
    ///     nothing.
    /// </summary>
    /// <remarks>
    ///     Cancelling first leaves no moment in which intake is closed but the token is live. The loop checks the
    ///     token before each command, so in the other order a command could pass that check between the two
    ///     steps and start with a live token after the host started stopping. Now any command that starts once
    ///     <see cref="IsStopped"/> is true already holds a cancelled token, like the command in flight.
    /// </remarks>
    private void Stop()
    {
        try
        {
            _shutdown.Cancel();
        }
        catch (Exception)
        {
            // Cancel() surfaces exceptions from downstream registrations; teardown proceeds regardless.
        }

        lock (_gate)
        {
            _stopped = true;
        }

        _ = _queue.Writer.TryComplete();
    }

    private async Task RunAsync()
    {
        // Captured once: Dispose() disposes the source only after this loop has finished.
        var ct = _shutdown.Token;
        try
        {
            await foreach (var (workspaceId, sessionId) in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                int? deleted;
                try
                {
                    deleted = await SweepAsync(workspaceId, sessionId, ct).ConfigureAwait(false);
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

                // Counted from completion, not from when the sweep was queued: a first sweep of a large
                // workspace can run for a long time, and a retry an hour after it STARTED could be due already.
                var finishedAt = _time.GetTimestamp();
                lock (_gate)
                {
                    _nextSweep[workspaceId] = new Cooldown(finishedAt, deleted is null ? RetryInterval : SweepInterval);
                }

                _ = Interlocked.Increment(ref _completedSweeps);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown.
        }
    }

    /// <summary>A fixed name for the step an exit code reports, safe to log.</summary>
    private static string StageOf(int exitCode) =>
        exitCode switch
        {
            70 => "setup",
            71 => "directory check",
            72 => "selection",
            73 => "listing",
            _ => "shell",
        };

    /// <summary>
    ///     Reads <c>stale=N deleted=M failed=F last=K</c>, and rejects anything the script could not have
    ///     printed: counts over the batch, or a cursor that does not move past <paramref name="cursor"/>,
    ///     which would otherwise repeat the same batch until the command cap.
    /// </summary>
    private static bool TryParse(string output, string cursor, int groupsPerCall, out Batch batch)
    {
        batch = default;
        var parts = output.Trim().Split(' ');
        if (
            parts.Length != 4
            || !TryReadCount(parts[0], "stale=", out var stale)
            || !TryReadCount(parts[1], "deleted=", out var deleted)
            || !TryReadCount(parts[2], "failed=", out var failed)
            || !parts[3].StartsWith("last=", StringComparison.Ordinal)
        )
        {
            return false;
        }

        var last = parts[3]["last=".Length..];
        var tried = Math.Min(stale, groupsPerCall);
        var valid =
            deleted + failed <= tried
            && (stale == 0 ? last == NoCursor : IsShortId(last) && string.CompareOrdinal(last, cursor) > 0);
        batch = new Batch(stale, deleted, failed, last);
        return valid;
    }

    private static bool TryReadCount(string part, string prefix, out int value)
    {
        value = 0;
        return part.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(part[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsShortId(string value) =>
        value.Length == WorkspaceTranscriptLine.ShortIdLength
        && value.All(c => c is (>= 'a' and <= 'z') or (>= '2' and <= '7'));

    private readonly record struct Batch(int Stale, int Deleted, int Failed, string Last);

    /// <summary>
    ///     A workspace's next sweep is due once <paramref name="Wait"/> has elapsed since
    ///     <paramref name="Since"/>, a <see cref="TimeProvider.GetTimestamp"/> reading. Elapsed time, not the
    ///     wall clock: a step of the system clock moves no due time.
    /// </summary>
    private readonly record struct Cooldown(long Since, TimeSpan Wait);
}
