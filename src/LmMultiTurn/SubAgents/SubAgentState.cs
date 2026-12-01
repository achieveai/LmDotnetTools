using System.Collections.Concurrent;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;

/// <summary>
/// Lifecycle status of a sub-agent.
/// </summary>
public enum SubAgentStatus
{
    Queued,
    Running,
    Completed,
    Error,
    Stopped,
}

/// <summary>
/// Machine-readable reasons a sub-agent reached a terminal status without its own run classifying it.
/// </summary>
/// <remarks>
/// Stamped into <c>SubAgentSnapshot.FailureCode</c> exactly like a run's own
/// <c>RunCompletedMessage.ErrorCode</c>, so a reader that already understands failure codes does not
/// need a second vocabulary to learn why a child stopped.
/// </remarks>
public static class SubAgentFailureCodes
{
    /// <summary>
    /// The child was still running when its manager was disposed — the host process stopped underneath
    /// it. Distinct from a run that failed: nothing about the work went wrong, it simply ended with the
    /// process, and no later run of this child can ever resume it.
    /// </summary>
    public const string HostShutdown = "host_shutdown";

    /// <summary>
    /// The child was still running when the host replaced its parent's agent (for example, a provider
    /// switch the parent could not take in place). The process is still up, but the parent loop that
    /// owned the child was disposed, and the replacement has no way to resume it.
    /// </summary>
    public const string ParentRecreated = "parent_recreated";
}

/// <summary>Thrown when the bounded deferred-spawn queue has no remaining capacity.</summary>
public sealed class SubAgentQueueFullException(int capacity)
    : InvalidOperationException($"The sub-agent queue is full ({capacity} waiting). Retry after an agent completes.")
{
    public int Capacity { get; } = capacity;
}

/// <summary>
/// Summary of a single turn within a sub-agent's execution.
/// Used to provide lightweight progress visibility to the parent.
/// </summary>
public record SubAgentTurnSummary
{
    public required string MessageType { get; init; }
    public string? ToolName { get; init; }
    public string? ToolArgsPreview { get; init; }
    public string? TextPreview { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Typed snapshot of a single turn within a sub-agent's execution.
/// Used in batch observation results to provide structured recent activity.
/// </summary>
public sealed record SubAgentTurnSnapshot(
    string MessageType,
    string? ToolName,
    string? ToolArgsPreview,
    string? TextPreview,
    DateTimeOffset Timestamp
);

/// <summary>
/// Typed observation entry for a single target in a batch CheckAgents query.
/// Contains the original target, resolved identity, status, and recent turn history.
/// </summary>
public sealed record SubAgentObservationEntry
{
    public required string Target { get; init; }
    public string? AgentId { get; init; }
    public string? Name { get; init; }
    public required string Status { get; init; }
    public string? TemplateName { get; init; }
    public string? Task { get; init; }
    public IReadOnlyList<SubAgentTurnSnapshot> RecentTurns { get; init; } = [];
    public string? LastResult { get; init; }
    public bool SendToParentFailed { get; init; }
    public string? SendToParentError { get; init; }

    /// <summary>True when the agent was successfully resolved and is tracked by the manager.</summary>
    public bool IsFound => AgentId is not null;

    /// <summary>True when the agent has reached a terminal state (completed, error, or stopped).</summary>
    public bool IsTerminal => Status is "completed" or "error" or "stopped";
}

/// <summary>
/// Typed batch observation result for a CheckAgents query.
/// Contains an ordered entry per input target (including duplicates and unknowns) and summary counts.
/// </summary>
public sealed record SubAgentObservationBatch
{
    public required IReadOnlyList<SubAgentObservationEntry> Entries { get; init; }

    /// <summary>Total number of targets requested (including duplicates).</summary>
    public int Requested => Entries.Count;

    /// <summary>Count of entries with "running" status.</summary>
    public int Running => Entries.Count(x => x.Status == "running");

    /// <summary>Count of entries in terminal states (completed, error, stopped).</summary>
    public int Terminal => Entries.Count(x => x.IsTerminal);

    /// <summary>Count of entries with "not_found" status.</summary>
    public int NotFound => Entries.Count(x => x.Status == "not_found");
}

/// <summary>
/// How a <c>SubAgentManager.SendMessageAsync</c> continuation must proceed, decided atomically by
/// <see cref="SubAgentState.BeginContinuation"/> against a concurrent terminal completion and other
/// concurrent continuations.
/// </summary>
internal enum ContinuationMode
{
    /// <summary>Inject into the still-running loop under a send lease that terminal disposal awaits.</summary>
    Inject,

    /// <summary>Restart the finished run with a fresh provider; this caller owns the restart.</summary>
    Restart,

    /// <summary>Another caller owns an in-flight restart; await it, then re-evaluate.</summary>
    AwaitRestart,
}

/// <summary>
/// Result of <see cref="SubAgentState.BeginContinuation"/>. For <see cref="ContinuationMode.AwaitRestart"/>,
/// <see cref="RestartCompleted"/> completes when the owning restart finishes.
/// </summary>
internal readonly record struct ContinuationDecision(ContinuationMode Mode, Task? RestartCompleted);

/// <summary>
/// How a presentation-only observer must proceed after the instance it was subscribed to ends its
/// stream, as decided atomically by <see cref="SubAgentState.DecideAfterStreamEnd"/> against the
/// replacement signal and the restart-in-progress flag. Deterministic: it never depends on elapsed time.
/// </summary>
internal enum ObservationContinuation
{
    /// <summary>
    /// A restart/teardown has already signalled, or an owned-provider restart is in flight and WILL
    /// complete the replacement signal: await that signal (no timeout) to pick up the new live instance
    /// (or <c>null</c> at teardown) and either re-subscribe or end.
    /// </summary>
    AwaitReplacement,

    /// <summary>
    /// No restart is in flight and no replacement was signalled: the subscription was removed by a
    /// slow-subscriber backpressure DROP while the instance stays alive. End the observation so the
    /// focus socket closes and the client reconnects + replays.
    /// </summary>
    EndStream,
}

/// <summary>
/// Mutable state tracker for a running sub-agent instance.
/// Internal to the SubAgents module; not exposed to consumers.
/// </summary>
internal class SubAgentState
{
    public required string AgentId { get; init; }
    public required string TemplateName { get; init; }
    public required string Task { get; init; }
    public required IMultiTurnAgent Agent { get; set; }

    // Serializes actual loop-run admission with the monitor's completion classification.
    internal SemaphoreSlim RunTransition { get; } = new(1, 1);
    internal string? AdmittedRunId { get; set; }

    // The gate for the currently admitted operation. Replaced only when another operation
    // admits a run; the monitor captures it before settling that run's outbound effects.
    internal FinalReportCompletionGate? FinalReportGate { get; set; }

    // Where this sub-agent came from, captured once at spawn time. It lives here rather than in
    // SpawnAsync's locals because a restart rebuilds the loop long after the spawning run ended:
    // by then the parent's CurrentRunId has moved on, and re-deriving lineage would attribute the
    // rebuilt agent to whatever run happens to be in flight. AgentLineage.None when the parent
    // observes no lifecycle at all.
    public AgentLineage Lineage { get; init; } = AgentLineage.None;

    // Presentation-only "agent replaced" signal. An owned-provider restart disposes the old loop
    // instance and swaps in a fresh one (SubAgentManager.RestartRunAsync); an external observer whose
    // subscription is bound to the OLD instance sees its stream end on that dispose. This awaitable lets
    // such an observer follow the swap: it captures (Agent, AgentReplacedTask) together via
    // SnapshotForObservation BEFORE subscribing, and when the old stream ends it awaits this task to obtain
    // the replacement instance (or null at teardown) and re-subscribe. It is set with RunContinuationsAsynchronously so completing it never runs an
    // observer's continuation inline under a restart/dispose path. It does NOT participate in execution
    // and is never awaited by the run/monitor/restart machinery.
    private volatile TaskCompletionSource<IMultiTurnAgent?> _agentReplaced = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Guards the (Agent, _agentReplaced) pair so a presentation-only observer can capture BOTH under one
    // critical section (SnapshotForObservation) while an owned-provider restart swaps BOTH atomically
    // (SwapLiveAgentAndSignalReplaced). Without this an observer's two independent reads could pair a
    // signal from one restart epoch with an agent from another (torn read). Dedicated to this pair only —
    // no awaits run under it and it never nests with _lifecycleLock — so it cannot deadlock.
    private readonly object _observationLock = new();

    // Restart-intent flag guarded by _observationLock: set true by SignalRestartStarting the instant an
    // owned-provider restart has BUILT its replacement and is about to dispose the current live instance
    // (which ends observers' streams), and cleared when the replacement is delivered
    // (SwapLiveAgentAndSignalReplaced) or the agent is torn down (SignalAgentReplaced(null)). It lets
    // DecideAfterStreamEnd tell a genuine restart (replacement signal guaranteed to arrive — wait for it,
    // no timeout) apart from a backpressure DROP (no signal coming — end promptly), deterministically and
    // WITHOUT any elapsed-time heuristic. True across a single dispose->swap window, or, for a loop
    // released while idle (InstallReleasedAgent), until the next continuation rebuilds it.
    private bool _restartInProgress;

    /// <summary>
    /// The template and spawn inputs needed to recreate a completed owned-provider run before a
    /// continuation. Borrowed providers retain the existing loop.
    /// </summary>
    public required SubAgentTemplate Template { get; init; }
    public string? ModelOverride { get; init; }

    /// <summary>
    /// The spawn's requested model-intelligence tier (the <c>modelIntelligence</c> Agent-tool argument /
    /// workflow task tier), or null when none was requested. Captured at spawn so an owned-provider
    /// restart re-resolves the same tier through the host's <see cref="SubAgentOptions.TierModelResolver"/>
    /// rather than dropping back to the parent model. When it resolves, it wins over
    /// <see cref="ModelOverride"/>; the override applies only when the tier resolves to no model.
    /// </summary>
    public int? ModelIntelligence { get; init; }

    /// <summary>
    /// Stable host-policy label attached to the authoritative spawn selection, or null when the model/tier
    /// came directly from the caller. Retained so an owned-provider restart preserves truthful provenance.
    /// </summary>
    public string? AuthoritativeModelSelectionSource { get; init; }

    /// <summary>The final resolved model this sub-agent was built with (override &gt; template &gt; parent, after
    /// characteristics processing) — captured at creation so descendant usage is billed to the model that
    /// actually handled the request, not a value re-derived later that could diverge. Refreshed on an
    /// owned-provider restart (the characteristics factory is re-invoked and may resolve differently).</summary>
    public string? EffectiveModelId { get; set; }

    /// <summary>The intelligence tier that selected <see cref="EffectiveModelId"/>, or null when the
    /// model came from an explicit override/template or parent inheritance.</summary>
    public int? EffectiveModelIntelligence { get; set; }

    /// <summary>Stable explanation of the winning model-selection input.</summary>
    public string ModelSelectionSource { get; set; } = "parent";

    /// <summary>Normalized effort selected before provider capability shaping.</summary>
    public string? RequestedReasoningEffort { get; set; }

    /// <summary>Provider capability-shaped effort placed on the request, or null when omitted.</summary>
    public string? ShapedReasoningEffort { get; set; }

    public string[]? AddTools { get; init; }
    public string[]? RemoveTools { get; init; }

    /// <summary>
    /// What this sub-agent can actually do, resolved once at construction from the loop's registered
    /// handlers (#671). Lives here rather than in a manager-side lookup so it shares the state's
    /// lifetime exactly: a record keyed separately would outlive a failed spawn's rollback, and the
    /// receipt would then describe an agent that never existed.
    /// </summary>
    public required SpawnCapabilityRecord SpawnCapability { get; init; }

    /// <summary>
    /// Provider pipeline created specifically for this sub-agent. Null means the provider is
    /// borrowed/shared and must not be disposed by this state.
    /// </summary>
    public IStreamingAgent? OwnedProviderAgent { get; private set; }

    // Owned-provider disposal progress. A single caller transitions Idle -> InProgress and performs
    // the disposal; concurrent callers back off. A successful disposal latches Disposed; a FAILED
    // attempt resets the guard to Idle so a later cleanup path (completion, restart, manager dispose)
    // can retry instead of leaking the provider — the guard is never permanently latched on failure.
    private const int OwnedProviderDisposeIdle = 0;
    private const int OwnedProviderDisposeInProgress = 1;
    private const int OwnedProviderDisposeDisposed = 2;
    private int _ownedProviderDisposeState;

    // Latched once this run parks on its own AskUserQuestion; consumed by the first completion that
    // either settles the caller or is absorbed as a text-free post-answer run. See ParkedOnQuestion.
    private int _parkedOnQuestion;

    /// <summary>
    /// Guards the sub-agent lifecycle bookkeeping — the status transition, the outstanding inject-send
    /// lease count, and the single-flight restart claim — so a continuation's admission decision, a
    /// terminal owned-provider disposal, and a restart never interleave incorrectly. Only synchronous
    /// work runs under this lock (no awaits), so a blocking/backpressured send or a slow provider
    /// disposal can never deadlock it; the awaitable coordination is done via the drain/restart signals.
    /// </summary>
    private readonly object _lifecycleLock = new();

    // Terminal owned-provider disposal is in progress. Once set (for an owned provider) no new
    // inject-continuation is admitted — a concurrent SendMessage is routed to a fresh-provider restart
    // instead of injecting into the provider being disposed.
    private bool _terminating;

    // Count of admitted inject-continuations whose SendAsync is still in flight. A terminal disposal
    // waits for this to reach zero (via _sendLeasesDrained) so disposal can never overlap a send
    // through the owned provider.
    private int _activeSendLeases;
    private TaskCompletionSource<bool>? _sendLeasesDrained;

    // Single-flight restart claim. Exactly one caller restarts a finished run; concurrent continuations
    // await _restartCompleted and then re-evaluate (the restart flips the loop back to Running, so they
    // inject into it) — so two callers can never both enter RestartRunAsync.
    private bool _restarting;
    private TaskCompletionSource<bool>? _restartCompleted;

    // Per-run lifecycle cancellation. Cancelled when a terminal owned-provider disposal begins so an
    // admitted inject send that is wedged on a stalled channel/provider is unblocked (it links this
    // token, not only the caller's) and its lease can drain — otherwise the terminal drain could wait
    // forever on a caller token that never cancels. Re-armed per run epoch by ResetLifecycleCts.
    private CancellationTokenSource _lifecycleCts = new();

    // Set when a TERMINAL owned-provider disposal throws: the provider may be partially torn down, so a
    // continuation must NOT reuse it — the restart path rebuilds a fresh provider (retrying disposal of
    // this one) instead. Cleared when a fresh provider is assigned via SetOwnedProviderAgent.
    private volatile bool _ownedProviderTerminalDisposeFailed;

    // Set when the live Agent loop is disposed while this state stays registered (restart-failure
    // cleanup); cleared when a replacement loop is installed. See HasDisposedAgentLoop.
    private bool _agentLoopDisposed;

    // Monotonic run-instance counter. A restart opens a new generation (BeginRunGeneration) before the
    // restarted loop can report completion; the terminal completion for that run records it in
    // _terminalGeneration. The restart's own "arm Running" publish (TryArmRunning) is guarded by this so
    // a run that completed-and-disposed before the publish executed cannot be resurrected to Running.
    private long _runGeneration;
    private long _terminalGeneration = -1;

    // Bumped by every published status transition. A completion's ORDERED SIDE EFFECTS (the durable
    // metadata push, the directory status publish) run off RunTransition so a warm loop's next run can
    // be admitted while they are still in flight, which means they can be overtaken. The epoch captured
    // when the transition committed is how a late effect recognises that it is describing a run the
    // child has already moved past, and declines to publish over it.
    private long _lifecycleEpoch;

    private static TaskCompletionSource<bool> NewLifecycleSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Optional caller-supplied handle so SendMessage can address this agent by name.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// When true (background spawn/continuation), run completion is relayed to the
    /// parent as an injected user message. When false (synchronous call), the tool
    /// handler awaiting <see cref="Completion"/> returns the result directly instead.
    /// </summary>
    private volatile bool _notifyParentOnCompletion;
    public bool NotifyParentOnCompletion
    {
        get => _notifyParentOnCompletion;
        set => _notifyParentOnCompletion = value;
    }

    /// <summary>
    /// Serializes the terminal-completion relay decision against an observer trying to suppress it.
    /// Reading <see cref="NotifyParentOnCompletion"/> and acting on it are two steps, and a bare
    /// volatile read cannot make them one: a completion landing between an observer's check and its
    /// write relays the result AND leaves <see cref="Completion"/> resolved, so the observer fires
    /// too and the same result reaches the parent twice. No await ever runs under this lock and it
    /// never nests with <c>_lifecycleLock</c>. It is taken INSIDE <c>_completionLock</c> by
    /// <see cref="ResetCompletionIfFinished"/> and never the other way round (the three relay methods
    /// below take it alone and call nothing), so it cannot deadlock.
    /// </summary>
    private readonly object _completionRelayLock = new();

    /// <summary>True once the TERMINAL completion relay for THE CURRENT RUN has actually been
    /// dispatched to the parent. Not set by the non-terminal "awaiting answer" relay, which delivers
    /// no result. Scoped to the run, exactly like the completion latch it shadows: a continuation
    /// opens a new run and clears it in <see cref="ResetCompletionIfFinished"/>, because a result
    /// relayed for the previous run says nothing about the one now in flight.</summary>
    private bool _completionRelayDispatched;

    /// <summary>
    /// Atomically decides whether this sub-agent's terminal completion relays to the parent, and
    /// records the decision. Called exactly once per terminal completion, immediately before the
    /// relay would be sent. Returns false when an observer has already claimed delivery.
    /// </summary>
    public bool TryClaimCompletionRelay()
    {
        lock (_completionRelayLock)
        {
            if (!_notifyParentOnCompletion)
            {
                return false;
            }

            _completionRelayDispatched = true;
            return true;
        }
    }

    /// <summary>
    /// Atomically suppresses the automatic completion relay on behalf of an observer that will
    /// deliver the result itself (a <c>subagent</c> trigger wait). Returns <c>false</c> when the
    /// relay has ALREADY been dispatched — the parent has the result, and the observer must not
    /// deliver a second copy.
    /// </summary>
    public bool TrySuppressCompletionRelay()
    {
        lock (_completionRelayLock)
        {
            if (_completionRelayDispatched)
            {
                return false;
            }

            _notifyParentOnCompletion = false;
            return true;
        }
    }

    /// <summary>
    /// Restores the automatic completion relay when an observer gives up before the completion
    /// landed, so a cancelled/timed-out wait never strands the eventual result. A no-op once the
    /// relay has been dispatched.
    /// </summary>
    public void RestoreCompletionRelay()
    {
        lock (_completionRelayLock)
        {
            if (!_completionRelayDispatched)
            {
                _notifyParentOnCompletion = true;
            }
        }
    }

    public Task? RunTask { get; set; }
    public Task? MonitorTask { get; set; }
    public CancellationTokenSource Cts { get; set; } = new();
    public ConcurrentQueue<SubAgentTurnSummary> TurnBuffer { get; } = new();

    private volatile SubAgentStatus _status = SubAgentStatus.Running;
    public SubAgentStatus Status
    {
        get => _status;
        set => _status = value;
    }

    /// <summary>
    /// UTC instant the sub-agent reached its terminal status, captured once at the transition
    /// (<see cref="BeginTerminalDisposalAsync"/> / <see cref="MarkRunFaulted"/>) rather than
    /// recomputed later, so a caller that durably stamps it never sees the value drift forward on a
    /// subsequent idempotent refresh. Null while <see cref="Status"/> is <see cref="SubAgentStatus.Running"/>.
    /// Guarded by <see cref="_lifecycleLock"/> (a struct, so plain reads/writes are not atomic).
    /// </summary>
    private DateTimeOffset? _terminalAtUtc;
    public DateTimeOffset? TerminalAtUtc
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _terminalAtUtc;
            }
        }
    }

    /// <summary>
    /// Machine-readable reason of the run that reached <see cref="SubAgentStatus.Error"/>
    /// (<see cref="Messages.RunCompletedMessage.ErrorCode"/>), captured with <see cref="TerminalAtUtc"/> at the same
    /// transition and cleared with it, so a restarted child never reports its previous run's failure. Also
    /// carries <see cref="SubAgentFailureCodes.HostShutdown"/> for a child settled by
    /// <see cref="TryMarkStoppedAtShutdown"/>. Null for a completed run, a failure without a code, and a
    /// monitor fault. Guarded by <see cref="_lifecycleLock"/>.
    /// </summary>
    private string? _failureCode;
    public string? FailureCode
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _failureCode;
            }
        }
    }

    /// <summary>
    /// Decides — atomically against a concurrent terminal completion and other concurrent
    /// continuations — how <c>SubAgentManager.SendMessageAsync</c> must continue this sub-agent, and
    /// records the continuation's relay preference.
    /// <list type="bullet">
    /// <item><description><see cref="ContinuationMode.Inject"/>: the loop is running and no owned-provider
    /// disposal is under way. A send lease is taken; the caller injects, then calls
    /// <see cref="EndInjectLease"/>. A terminal disposal awaits this lease, so a send can never race the
    /// provider being disposed.</description></item>
    /// <item><description><see cref="ContinuationMode.Restart"/>: the run finished (or its owned provider
    /// is being disposed). This caller owns the restart; it runs <c>RestartRunAsync</c> then calls
    /// <see cref="EndRestart"/>.</description></item>
    /// <item><description><see cref="ContinuationMode.AwaitRestart"/>: another caller already owns the
    /// restart. The caller awaits <see cref="ContinuationDecision.RestartCompleted"/> and re-evaluates —
    /// the restart flips the loop back to Running, so the retry injects into it.</description></item>
    /// </list>
    /// </summary>
    public ContinuationDecision BeginContinuation(bool notifyParentOnCompletion)
    {
        lock (_lifecycleLock)
        {
            _notifyParentOnCompletion = notifyParentOnCompletion;

            // Inject into the live loop only when it is genuinely running AND an owned-provider terminal
            // disposal is not under way. Once disposal has begun for an owned provider, route to restart
            // so we never inject through a provider that is being torn down.
            if (_status == SubAgentStatus.Running && !(_terminating && OwnedProviderAgent is not null))
            {
                _activeSendLeases++;
                return new ContinuationDecision(ContinuationMode.Inject, null);
            }

            if (_restarting)
            {
                _restartCompleted ??= NewLifecycleSignal();
                return new ContinuationDecision(ContinuationMode.AwaitRestart, _restartCompleted.Task);
            }

            _restarting = true;
            _restartCompleted = NewLifecycleSignal();
            return new ContinuationDecision(ContinuationMode.Restart, null);
        }
    }

    /// <summary>
    /// Releases an inject send lease taken by <see cref="BeginContinuation"/> or
    /// <see cref="TryBeginInjectLease"/> (call in a finally after the inject SendAsync). When the last
    /// lease drains during a terminal disposal, the waiting disposal is signalled so it can proceed.
    /// </summary>
    public void EndInjectLease()
    {
        lock (_lifecycleLock)
        {
            _activeSendLeases--;
            if (_activeSendLeases == 0 && _sendLeasesDrained is not null)
            {
                _ = _sendLeasesDrained.TrySetResult(true);
            }
        }
    }

    /// <summary>
    /// Side-effect-free inject-lease acquire for OUT-OF-BAND context delivery (a sandbox-discovered
    /// directory <c>CLAUDE.md</c>/<c>AGENTS.md</c> routed to the sub-agent that opened the file), used by
    /// <c>SubAgentManager.TryDeliverToRunningAsync</c>. Unlike <see cref="BeginContinuation"/>, it does NOT
    /// mutate <see cref="NotifyParentOnCompletion"/> and does NOT claim the single-flight restart: a
    /// context delivery must never alter the sub-agent's parent-relay preference nor race the Wait/trigger
    /// state machine. Admits ONLY when the loop is genuinely Running and no terminal disposal has begun —
    /// conservatively refusing the completion boundary so late context is dropped, never restarted — and
    /// takes a send lease on the SAME counter <see cref="EndInjectLease"/> releases, so a terminal disposal
    /// drains it before disposing the owned provider. Pair a <c>true</c> return with
    /// <see cref="EndInjectLease"/> in a finally.
    /// </summary>
    /// <returns><c>true</c> if a lease was granted (caller must inject then <see cref="EndInjectLease"/>);
    /// <c>false</c> if the target is finished or terminating (caller drops the delivery).</returns>
    internal bool TryBeginInjectLease()
    {
        lock (_lifecycleLock)
        {
            if (_status == SubAgentStatus.Running && !_terminating)
            {
                _activeSendLeases++;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Releases the restart claim taken by <see cref="BeginContinuation"/> (call in a finally after
    /// <c>RestartRunAsync</c>, success or failure) and wakes any continuations awaiting the restart so
    /// they re-evaluate against the re-armed (or still-finished, on failure) status.
    /// </summary>
    public void EndRestart()
    {
        TaskCompletionSource<bool>? toSignal;
        lock (_lifecycleLock)
        {
            _restarting = false;
            toSignal = _restartCompleted;
            _restartCompleted = null;
        }

        _ = toSignal?.TrySetResult(true);
    }

    /// <summary>
    /// Run completions whose side effects (the terminal store push, the status publish, the parent relay)
    /// the monitor still owes. They run off the run-transition gate and on the monitor's token, so an idle
    /// release or unload that cancelled the monitor meanwhile would drop them - a background sub-agent's
    /// only answer with them (#830). The monitor reserves one BEFORE the completion can settle the run, so
    /// <see cref="IsSettled"/> never reports a child that still owes them.
    /// </summary>
    private int _pendingCompletionEffects;

    /// <summary>Reserves a run completion's side effects; pair with <see cref="EndCompletionEffects"/>.</summary>
    internal void BeginCompletionEffects() => Interlocked.Increment(ref _pendingCompletionEffects);

    /// <summary>Releases a reservation taken by <see cref="BeginCompletionEffects"/>.</summary>
    internal void EndCompletionEffects() => Interlocked.Decrement(ref _pendingCompletionEffects);

    /// <summary>
    /// Claims this FINISHED sub-agent for an idle release (#830): the manager disposes its loop to free
    /// memory, and the next continuation rebuilds it from its transcript. The claim is the restart slot
    /// <see cref="BeginContinuation"/> hands out, so a continuation arriving during the release awaits
    /// it (<see cref="ContinuationMode.AwaitRestart"/>) and then restarts the released agent rather than
    /// injecting into a loop being disposed. Release the claim with <see cref="EndRestart"/>.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> unless the run is terminal, no restart or terminal settle is under way, no
    /// send is in flight, the monitor has finished the run's completion side effects, and the loop has not
    /// already been released.
    /// </returns>
    internal bool TryBeginRelease()
    {
        lock (_lifecycleLock)
        {
            if (!IsSettledLocked() || Volatile.Read(ref _agentLoopDisposed))
            {
                return false;
            }

            _restarting = true;
            _restartCompleted = NewLifecycleSignal();
            return true;
        }
    }

    /// <summary>
    /// Whether this sub-agent is finished and nothing is under way on it: its run is terminal, and no
    /// restart, release, terminal settle, send, or completion side effect is in progress. See
    /// <see cref="SubAgentManager.TryQuiesce"/>.
    /// </summary>
    internal bool IsSettled
    {
        get
        {
            lock (_lifecycleLock)
            {
                return IsSettledLocked();
            }
        }
    }

    private bool IsSettledLocked() =>
        _status is SubAgentStatus.Completed or SubAgentStatus.Error or SubAgentStatus.Stopped
        && !_restarting
        && !_terminating
        && _activeSendLeases == 0
        && Volatile.Read(ref _pendingCompletionEffects) == 0;

    /// <summary>
    /// Settles a run against continuation admission. Blocks new owned-provider inject admissions and
    /// drains outstanding sends before publishing its outcome. A lifecycle-cancelled send is retried
    /// by the manager. The provider remains owned by the reusable loop until runtime teardown.
    /// </summary>
    /// <param name="isError">True when the run ended in <see cref="SubAgentStatus.Error"/>.</param>
    /// <param name="failureCode">The failed run's machine-readable reason, recorded as <see cref="FailureCode"/>.</param>
    public async Task BeginTerminalDisposalAsync(bool isError, string? failureCode = null)
    {
        Task? drain = null;
        CancellationTokenSource? toCancel = null;
        lock (_lifecycleLock)
        {
            _terminating = true;

            // Only an owned provider is disposed at completion, so only then is there anything a send
            // could race; wait for outstanding inject leases to drain before flipping terminal.
            if (OwnedProviderAgent is not null && _activeSendLeases > 0)
            {
                _sendLeasesDrained = NewLifecycleSignal();
                drain = _sendLeasesDrained.Task;

                // Unblock a wedged in-flight inject send whose caller token may never fire, so its lease
                // can drain and this disposal isn't stuck forever. Cancel OUTSIDE the lock (below):
                // Cancel() can run linked-token continuations synchronously.
                toCancel = _lifecycleCts;
            }
        }

        // Cancel outside the lock to unblock a wedged in-flight inject send (see above). Cancel() runs
        // linked-token callbacks synchronously and, with the default throwOnFirstException=false, still
        // cancels the token and invokes EVERY callback before aggregating any that threw. So a throwing
        // callback must NOT abort the drain/terminal/disposal transition below — swallow the aggregate;
        // the cancellation itself has fully propagated.
        try
        {
            toCancel?.Cancel();
        }
        catch (AggregateException)
        {
            // A linked-token callback threw; the lifecycle token is already cancelled, so proceed.
        }

        if (drain is not null)
        {
            await drain;
            lock (_lifecycleLock)
            {
                _sendLeasesDrained = null;
            }
        }

        lock (_lifecycleLock)
        {
            // Record which run generation reached terminal so a racing restart's TryArmRunning cannot
            // resurrect this now-disposing run back to Running with an about-to-be-disposed provider.
            _terminalGeneration = _runGeneration;
            _status = isError ? SubAgentStatus.Error : SubAgentStatus.Completed;
            _terminalAtUtc = DateTimeOffset.UtcNow;
            _failureCode = isError ? failureCode : null;
            _lifecycleEpoch++;
        }
    }

    /// <summary>
    /// The current lifecycle epoch: the identity of the most recently published status transition.
    /// Captured by a completion the instant its transition commits, so the ordered side effects it
    /// hands back can tell whether they are still describing the child's current state.
    /// </summary>
    internal long LifecycleEpoch
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _lifecycleEpoch;
            }
        }
    }

    /// <summary>
    /// True while <paramref name="epoch"/> is still the child's latest published status transition —
    /// that is, while a side effect captured at that epoch may still publish. False once a newer run
    /// has been admitted, restarted, or faulted in the meantime.
    /// </summary>
    internal bool IsCurrentLifecycleEpoch(long epoch)
    {
        lock (_lifecycleLock)
        {
            return _lifecycleEpoch == epoch;
        }
    }

    /// <summary>
    /// Clears the terminal-disposal flag after the owned provider has been disposed (call in a finally),
    /// so a subsequent restart's re-arm to Running admits injects again.
    /// </summary>
    public void EndTerminalDisposal()
    {
        lock (_lifecycleLock)
        {
            _terminating = false;
        }
    }

    /// <summary>
    /// Returns a cancellation source that fires when EITHER the caller's token or this run's lifecycle
    /// token (cancelled at terminal owned-provider disposal) fires. The inject-send path passes the
    /// resulting token so a terminal disposal can unblock a stalled send; the caller disposes the source.
    /// </summary>
    public CancellationTokenSource LinkLifecycleToken(CancellationToken caller)
    {
        lock (_lifecycleLock)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(caller, _lifecycleCts.Token);
        }
    }

    /// <summary>
    /// Re-arms the per-run lifecycle cancellation for a new run epoch (call from the restart transition
    /// before the restarted loop can admit injects). Disposes the previous, already-cancelled source.
    /// </summary>
    public void ResetLifecycleCts()
    {
        CancellationTokenSource old;
        lock (_lifecycleLock)
        {
            old = _lifecycleCts;
            _lifecycleCts = new CancellationTokenSource();
        }

        old.Dispose();
    }

    /// <summary>Reactivates a loop without changing the generation held by its existing monitor.</summary>
    internal void ReactivateCurrentEpoch()
    {
        lock (_lifecycleLock)
        {
            _terminalGeneration = -1;
            _terminalAtUtc = null;
            _failureCode = null;
            _status = SubAgentStatus.Running;
            _lifecycleEpoch++;
        }
    }

    /// <summary>
    /// Settles a child that is still <see cref="SubAgentStatus.Running"/> or
    /// <see cref="SubAgentStatus.Queued"/> when its manager is disposed: the host is stopping, so this
    /// run will never reach a terminal transition of its own and nothing else would ever record one.
    /// Uses the SAME generation-aware transition a graceful terminal completion uses, so a racing
    /// <see cref="TryArmRunning"/> cannot put the child back to Running behind the teardown, and bumps
    /// the lifecycle epoch so the caller can push the result durably through the epoch guard.
    /// </summary>
    /// <param name="failureCode">
    /// Why the child stopped (<see cref="SubAgentFailureCodes.HostShutdown"/>). Recorded as
    /// <see cref="FailureCode"/> so a reader can tell "the host went away" from a run that failed.
    /// </param>
    /// <param name="lifecycleEpoch">The epoch this transition published, for the durable push.</param>
    /// <returns>
    /// True when this call performed the transition. False when the child had ALREADY reached a
    /// terminal status — its own outcome is the truthful one and must not be overwritten with
    /// <see cref="SubAgentStatus.Stopped"/>.
    /// </returns>
    internal bool TryMarkStoppedAtShutdown(string failureCode, out long lifecycleEpoch)
    {
        lock (_lifecycleLock)
        {
            if (_status is not (SubAgentStatus.Running or SubAgentStatus.Queued))
            {
                lifecycleEpoch = _lifecycleEpoch;
                return false;
            }

            _terminalGeneration = _runGeneration;
            _status = SubAgentStatus.Stopped;
            _terminalAtUtc = DateTimeOffset.UtcNow;
            _failureCode = failureCode;
            lifecycleEpoch = ++_lifecycleEpoch;
            return true;
        }
    }

    /// <summary>
    /// Seeds a sub-agent restored from its record after its parent was rebuilt (#868) with the state an
    /// idle release leaves behind: finished, its run's completion resolved, and its answer already
    /// delivered (the parent's transcript holds it). Call before the state is registered.
    /// </summary>
    /// <param name="status">The finished status the record holds.</param>
    /// <param name="terminalAtUtc">When the recorded run finished.</param>
    /// <param name="failureCode">The recorded run's failure code, if any.</param>
    /// <param name="lastResult">The recorded run's last answer, if any.</param>
    /// <param name="errorMessage">The message the recorded run's completion failed with, if it failed.</param>
    internal void RestoreFinished(
        SubAgentStatus status,
        DateTimeOffset? terminalAtUtc,
        string? failureCode,
        string? lastResult,
        string? errorMessage
    )
    {
        lock (_lifecycleLock)
        {
            _terminalGeneration = _runGeneration;
            _status = status;
            _terminalAtUtc = terminalAtUtc;
            _failureCode = failureCode;
            _lifecycleEpoch++;
        }

        LastResult = lastResult;

        // Resolved as the finished run left it, so a waiter returns at once rather than hanging on a run
        // that already ended, and sees the error it would have seen before the rebuild. A record without an
        // error message says only that the run failed.
        _ =
            status == SubAgentStatus.Completed ? TryCompleteWithResult(lastResult ?? "(no text response)")
            : errorMessage is not null
                ? TryCompleteWithException(SubAgentExecutionException.Restored(AgentId, TemplateName, errorMessage))
            : TryCompleteWithException(
                new SubAgentExecutionException(
                    AgentId,
                    TemplateName,
                    "the run failed before its parent was reloaded"
                        + (failureCode is null ? string.Empty : $" ({failureCode})")
                )
            );

        lock (_completionRelayLock)
        {
            _notifyParentOnCompletion = false;
            _completionRelayDispatched = true;
        }
    }

    /// <summary>Opens a new loop/monitor epoch for a restart.</summary>
    public long BeginRunGeneration()
    {
        lock (_lifecycleLock)
        {
            return ++_runGeneration;
        }
    }

    /// <summary>
    /// The current run generation (0 for the initial spawn; incremented by each restart). Read when
    /// starting a run's monitor so the monitor's fault path can record a generation-aware terminal.
    /// </summary>
    public long CurrentRunGeneration
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _runGeneration;
            }
        }
    }

    /// <summary>
    /// Publishes <see cref="SubAgentStatus.Running"/> for <paramref name="generation"/> UNLESS that run
    /// has already reached a terminal completion (its owned provider may already be disposed) — so a fast
    /// restarted run that completed before this publish executed is never resurrected to Running. Also
    /// clears any terminal instant left by a PRIOR generation's terminal transition, so a restarted run
    /// never reports a stale terminal timestamp or failure code while Running. Returns true if Running was published.
    /// </summary>
    public bool TryArmRunning(long generation)
    {
        lock (_lifecycleLock)
        {
            if (_terminalGeneration == generation)
            {
                return false;
            }

            _status = SubAgentStatus.Running;
            _terminalAtUtc = null;
            _failureCode = null;
            _lifecycleEpoch++;
            return true;
        }
    }

    /// <summary>
    /// Records a terminal <see cref="SubAgentStatus.Error"/> for <paramref name="generation"/> through the
    /// SAME generation-aware transition as a graceful terminal completion, so a racing restart's
    /// <see cref="TryArmRunning"/> cannot resurrect a monitor-faulted run back to Running. Applied only
    /// while that generation is still the current run (a newer restart supersedes an older run's fault).
    /// Returns true if the fault was actually recorded for this generation — callers use this to decide
    /// whether a durable causal persistence push is warranted (a superseded generation's fault must not
    /// race a newer restart's own Running publish).
    /// </summary>
    public bool MarkRunFaulted(long generation)
    {
        lock (_lifecycleLock)
        {
            if (_runGeneration != generation)
            {
                return false;
            }

            _terminalGeneration = generation;
            _status = SubAgentStatus.Error;
            _terminalAtUtc = DateTimeOffset.UtcNow;
            _failureCode = null;
            _lifecycleEpoch++;
            return true;
        }
    }

    /// <summary>
    /// True when a terminal owned-provider disposal threw for the current run: the provider is in an
    /// unknown/partial state and a continuation must rebuild a fresh one rather than reuse it.
    /// </summary>
    public bool OwnedProviderTerminalDisposeFailed => _ownedProviderTerminalDisposeFailed;

    /// <summary>
    /// Marks the current run's owned provider as failed-to-dispose at terminal completion so the restart
    /// path rebuilds a fresh provider (and retries disposing this one) instead of reusing it.
    /// </summary>
    public void MarkOwnedProviderTerminalDisposeFailed() => _ownedProviderTerminalDisposeFailed = true;

    /// <summary>
    /// True while this sub-agent is known to have parked on its own <c>AskUserQuestion</c> and no
    /// completion carrying a real result has settled since.
    /// </summary>
    /// <remarks>
    /// This is the state the monitor's terminal gate needs and the loop's deferred-call registry cannot
    /// give it (#262). That registry is the LIVE record of unresolved calls, so resolving the question —
    /// the very event that makes an answer imminent — empties it. Between the resolution and the
    /// answer-triggered run producing its text, a probe of the registry reports "no question pending" for
    /// a benign reason (it was answered), which is indistinguishable from the intended one (there never
    /// was one). Any run completion landing in that window was then read as genuinely terminal and settled
    /// the caller with the <c>"(no text response)"</c> placeholder; because a <c>TaskCompletionSource</c>
    /// settles once, the real answer that followed was discarded silently. A latch survives the
    /// resolution, so the window is closed by construction rather than by timing.
    ///
    /// <para>
    /// Deliberately per-state rather than per-run-generation, unlike most bookkeeping on this type. The
    /// latch is armed by an observed deferred <c>AskUserQuestion</c> placeholder, and the monitor absorbs
    /// at most two completions before a decision is reached: the asking run's OWN completion, which keeps
    /// the latch armed because a resolution always enqueues the follow-on run that carries the answer, and
    /// then at most one further run that never reached the model, which consumes it. Any other completion
    /// settles the caller and consumes it. Only one run per parking can arm the latch, so it cannot
    /// outlive the generation that set it by more than those two completions — exactly the span it is
    /// meant to cover. Stamping it with a generation would add a second thing to keep in sync (and a
    /// second way to get it wrong) to buy precision this bound already provides.
    /// </para>
    /// </remarks>
    public bool ParkedOnQuestion => Volatile.Read(ref _parkedOnQuestion) != 0;

    /// <summary>
    /// Records that this sub-agent parked on its own <c>AskUserQuestion</c>. Idempotent, and
    /// deliberately NOT cleared when the question is resolved — see <see cref="ParkedOnQuestion"/>.
    /// </summary>
    public void LatchParkedOnQuestion() => Volatile.Write(ref _parkedOnQuestion, 1);

    /// <summary>
    /// Consumes the parked latch. Called from the completion that settles the caller (with text or with
    /// an error) AND from a text-free post-answer completion the monitor absorbs that did not itself ask
    /// the question — so the latch spans the interval between parking and the real answer-derived result,
    /// but can never span more
    /// than one absorbed run. That bound is what keeps a legitimately text-free final run from wedging
    /// the caller forever; see the <c>awaitingAnswerText</c> branch in <c>SubAgentManager</c>.
    /// </summary>
    public void ClearParkedOnQuestion() => Volatile.Write(ref _parkedOnQuestion, 0);

    /// <summary>
    /// True once the live <see cref="Agent"/> loop itself has been disposed while this sub-agent stayed
    /// registered — the restart-failure cleanup's situation, which disposes the loop but deliberately
    /// keeps the agent in the registry (it is a pre-existing sub-agent whose restart attempt failed, not
    /// a partially-spawned one to roll back). A later restart MUST rebuild rather than send into the
    /// dead loop; the owned-provider flags do not cover this, since a sub-agent on a BORROWED provider
    /// has no owned provider to mark.
    /// </summary>
    public bool HasDisposedAgentLoop => Volatile.Read(ref _agentLoopDisposed);

    /// <summary>Records that <see cref="Agent"/> was disposed while this state remained registered.</summary>
    public void MarkAgentLoopDisposed() => Volatile.Write(ref _agentLoopDisposed, true);

    public IConversationStore? Store { get; set; }

    /// <summary>
    /// Set to true when SendToParentAsync fails, so CheckAgent/Peek can surface the error.
    /// </summary>
    public bool SendToParentFailed { get; set; }

    /// <summary>
    /// Error message from the most recent failed SendToParentAsync call.
    /// </summary>
    public string? SendToParentError { get; set; }

    /// <summary>
    /// Stores the final text result after the sub-agent completes.
    /// Populated from the last assistant TextMessage before RunCompletedMessage.
    /// </summary>
    public string? LastResult { get; set; }

    /// <summary>
    /// Signal resolved when the current run completes: the final assistant text on
    /// success, faulted on error, cancelled when the run ends without completing.
    /// Synchronous Agent/SendMessage calls await this to return the result as the
    /// tool result.
    /// </summary>
    public TaskCompletionSource<string> Completion { get; private set; } = CreateCompletionSource();

    public async ValueTask DisposeOwnedProviderAgentAsync()
    {
        if (OwnedProviderAgent is null)
        {
            return;
        }

        // Claim the disposal: only the caller that transitions Idle -> InProgress performs it; a
        // caller that finds it already Disposed (or another disposal in progress) backs off. Crucially
        // the guard is set to its terminal Disposed value only AFTER a successful DisposeAsync/Dispose;
        // a failed attempt resets it to Idle in the catch below so a later cleanup can retry rather
        // than leak the provider behind a guard that latched before the work actually succeeded.
        if (
            Interlocked.CompareExchange(
                ref _ownedProviderDisposeState,
                OwnedProviderDisposeInProgress,
                OwnedProviderDisposeIdle
            ) != OwnedProviderDisposeIdle
        )
        {
            return;
        }

        try
        {
            if (OwnedProviderAgent is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (OwnedProviderAgent is IDisposable disposable)
            {
                disposable.Dispose();
            }

            Volatile.Write(ref _ownedProviderDisposeState, OwnedProviderDisposeDisposed);
        }
        catch
        {
            // Disposal failed: reset the guard so a subsequent cleanup path can retry the disposal.
            Volatile.Write(ref _ownedProviderDisposeState, OwnedProviderDisposeIdle);
            throw;
        }
    }

    /// <summary>
    /// Indicates that the current run's owned provider has been disposed at completion and a
    /// continuation must create a fresh provider pipeline.
    /// </summary>
    public bool HasDisposedOwnedProviderAgent =>
        OwnedProviderAgent is not null && Volatile.Read(ref _ownedProviderDisposeState) == OwnedProviderDisposeDisposed;

    /// <summary>
    /// Assigns the provider created for the current run. This resets the per-run disposal guard
    /// when a completed owned-provider sub-agent is recreated for a continuation.
    /// </summary>
    public void SetOwnedProviderAgent(IStreamingAgent? ownedProviderAgent)
    {
        OwnedProviderAgent = ownedProviderAgent;
        Volatile.Write(ref _ownedProviderDisposeState, OwnedProviderDisposeIdle);
        _ownedProviderTerminalDisposeFailed = false;
    }

    /// <summary>
    /// Guards the read-check-replace of <see cref="Completion"/> against the monitor
    /// thread resolving the same source, so reset and resolution never race.
    /// </summary>
    private readonly object _completionLock = new();

    /// <summary>
    /// Replaces an already-resolved completion with a fresh one so a follow-up
    /// run (SendMessage continuation) can be awaited. A pending (unresolved)
    /// completion is kept — existing waiters observe the next resolution.
    /// </summary>
    /// <remarks>
    /// Clearing <see cref="_completionRelayDispatched"/> is part of the SAME step, not a separate
    /// courtesy: "the previous run's result already went to the parent" is only true of the run whose
    /// latch is being replaced. Left latched, the first background relay would make
    /// <see cref="TrySuppressCompletionRelay"/> return false forever and every later wait on this
    /// sub-agent would be rejected as a duplicate — a continued sub-agent could never be waited on
    /// again. The two live under different locks but must move together, so they move here, in one
    /// place, rather than at each continuation call site where they could drift apart.
    /// <para>
    /// Lock order is <c>_completionLock</c> then <c>_completionRelayLock</c>, and only ever that way:
    /// the three relay methods take <c>_completionRelayLock</c> alone and call nothing, so there is no
    /// path that could acquire them in the opposite order.
    /// </para>
    /// </remarks>
    public void ResetCompletionIfFinished()
    {
        lock (_completionLock)
        {
            if (!Completion.Task.IsCompleted)
            {
                return;
            }

            Completion = CreateCompletionSource();

            lock (_completionRelayLock)
            {
                _completionRelayDispatched = false;
            }
        }
    }

    /// <summary>
    /// Resolves the current completion with a successful result under the completion
    /// lock, so it cannot race a concurrent <see cref="ResetCompletionIfFinished"/>.
    /// </summary>
    public bool TryCompleteWithResult(string result)
    {
        lock (_completionLock)
        {
            return Completion.TrySetResult(result);
        }
    }

    /// <summary>
    /// Faults the current completion under the completion lock, so it cannot race a
    /// concurrent <see cref="ResetCompletionIfFinished"/>.
    /// </summary>
    public bool TryCompleteWithException(Exception exception)
    {
        lock (_completionLock)
        {
            return Completion.TrySetException(exception);
        }
    }

    private static TaskCompletionSource<string> CreateCompletionSource()
    {
        // RunContinuationsAsynchronously: the monitor task resolves this signal;
        // running waiter continuations inline would execute tool-handler code on
        // the monitor's subscription thread.
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Awaitable that completes when this sub-agent's live loop instance is replaced by an
    /// owned-provider restart (with the replacement instance) or when the manager tears the agent down
    /// (with <c>null</c>). Presentation-only: an external observer captures this BEFORE subscribing to
    /// <see cref="Agent"/>, so a swap that happens between the capture and the subscribe is not lost —
    /// when the old instance's stream ends the observer awaits this to pick up the new instance (or ends
    /// on <c>null</c>). Reading it never mutates state and never blocks the run/restart machinery.
    /// </summary>
    public Task<IMultiTurnAgent?> AgentReplacedTask => _agentReplaced.Task;

    /// <summary>
    /// Atomically captures the CURRENT live loop instance and its replacement awaitable together, under
    /// the same lock that <see cref="SwapLiveAgentAndSignalReplaced"/> uses for the restart swap. This is
    /// the read seam a presentation-only observer uses instead of two separate reads of <see cref="Agent"/>
    /// and <see cref="AgentReplacedTask"/>: because both are captured under one critical section, a restart
    /// racing the observer can never hand back a torn pair (an agent from one epoch with a signal from
    /// another). The returned <c>AgentReplaced</c> is precisely the signal that completes when the returned
    /// <c>Agent</c> is replaced (with the replacement) or torn down (with <c>null</c>). Reading never
    /// mutates state and never blocks the run/restart machinery.
    /// </summary>
    /// <returns>A consistent snapshot of the live agent and the awaitable for its next replacement.</returns>
    public (IMultiTurnAgent Agent, Task<IMultiTurnAgent?> AgentReplaced) SnapshotForObservation()
    {
        lock (_observationLock)
        {
            return (Agent, _agentReplaced.Task);
        }
    }

    /// <summary>
    /// Marks that an owned-provider restart has built its replacement instance and is ABOUT to dispose
    /// the current live instance (which ends any presentation-only observer's stream). Set under
    /// <c>_observationLock</c> BEFORE that dispose so a concurrent <see cref="DecideAfterStreamEnd"/> —
    /// triggered when the observer's stream ends on the dispose — deterministically sees a restart is in
    /// flight and awaits the replacement signal (which the imminent <see cref="SwapLiveAgentAndSignalReplaced"/>
    /// will complete) rather than treating the end as a backpressure drop. Cleared exactly when the
    /// replacement is delivered or the agent is torn down. Called ONLY on paths that end in a swap: the
    /// owned-provider restart, and an idle release, whose disposed loop forces the next restart to rebuild
    /// and swap (the borrowed-provider restart never swaps/disposes, so it must never set this flag or it
    /// would never be cleared).
    /// </summary>
    public void SignalRestartStarting()
    {
        lock (_observationLock)
        {
            _restartInProgress = true;
        }
    }

    /// <summary>
    /// Deterministic decision an observer makes after the instance it was subscribed to ends its stream:
    /// whether a replacement is coming (await it, no timeout) or the subscriber was dropped under
    /// backpressure (end). Computed under <c>_observationLock</c> — the same lock the restart swap and
    /// teardown signal use — so the read of the restart flag and the replacement signal is consistent
    /// with any concurrent swap. It never depends on elapsed time:
    /// <list type="bullet">
    /// <item><see cref="ObservationContinuation.AwaitReplacement"/> when <paramref name="capturedReplaced"/>
    /// has already completed (a restart or teardown signalled) — await it to obtain the new instance or
    /// <c>null</c>.</item>
    /// <item><see cref="ObservationContinuation.AwaitReplacement"/> when a restart is in flight
    /// (<c>_restartInProgress</c>): the imminent swap WILL complete <paramref name="capturedReplaced"/>, so
    /// wait for it with no timeout.</item>
    /// <item><see cref="ObservationContinuation.EndStream"/> otherwise: no restart and no signal means a
    /// genuine backpressure drop, so end so the socket closes and the client reconnects.</item>
    /// </list>
    /// </summary>
    /// <param name="capturedReplaced">The replacement awaitable the observer captured (via
    /// <see cref="SnapshotForObservation"/>) alongside the instance whose stream just ended.</param>
    /// <returns>Whether the observer should await the replacement or end the stream.</returns>
    public ObservationContinuation DecideAfterStreamEnd(Task<IMultiTurnAgent?> capturedReplaced)
    {
        ArgumentNullException.ThrowIfNull(capturedReplaced);
        lock (_observationLock)
        {
            if (capturedReplaced.IsCompleted || _restartInProgress)
            {
                return ObservationContinuation.AwaitReplacement;
            }

            return ObservationContinuation.EndStream;
        }
    }

    /// <summary>
    /// Owned-provider restart swap: atomically installs <paramref name="replacement"/> as the live
    /// <see cref="Agent"/> AND signals observers of the PREVIOUS instance's replacement, both under
    /// <c>_observationLock</c>. Doing the agent-set and the signal together (rather than as two separate
    /// steps) means a concurrent <see cref="SnapshotForObservation"/> observes either the whole old epoch
    /// or the whole new one — never a torn <c>(newAgent, oldSignal)</c>/<c>(oldAgent, newSignal)</c> pair.
    /// Also clears the restart-in-progress flag under the same lock, so it falls exactly as the
    /// replacement is delivered.
    /// </summary>
    /// <param name="replacement">The fresh loop instance that replaces the current one.</param>
    public void SwapLiveAgentAndSignalReplaced(IMultiTurnAgent replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        lock (_observationLock)
        {
            _restartInProgress = false;
            Agent = replacement;
            // The replacement is live, so whatever disposed the previous loop no longer forces a rebuild.
            Volatile.Write(ref _agentLoopDisposed, false);
            SignalAgentReplacedLocked(replacement);
        }
    }

    /// <summary>
    /// Idle release (#830): installs <paramref name="placeholder"/> in place of the loop the release has
    /// just disposed, so this registration stops holding that loop's memory, and forces the next
    /// continuation to rebuild (<see cref="HasDisposedAgentLoop"/>). Observers are NOT signalled: the
    /// release called <see cref="SignalRestartStarting"/> before the dispose, so a viewer waits for the
    /// rebuilt loop that <see cref="SwapLiveAgentAndSignalReplaced"/> will deliver, or for teardown.
    /// </summary>
    /// <param name="placeholder">A stand-in that reports itself disposed to every caller.</param>
    internal void InstallReleasedAgent(IMultiTurnAgent placeholder)
    {
        ArgumentNullException.ThrowIfNull(placeholder);
        lock (_observationLock)
        {
            _restartInProgress = true;
            Agent = placeholder;
            Volatile.Write(ref _agentLoopDisposed, true);
        }
    }

    /// <summary>
    /// Notifies observers waiting on <see cref="AgentReplacedTask"/> that the live loop instance changed.
    /// Called by manager teardown (with <c>null</c>) so any active observer unblocks and ends cleanly; the
    /// owned-provider restart path instead uses <see cref="SwapLiveAgentAndSignalReplaced"/> so the swap and
    /// the signal are atomic. Atomically installs a FRESH awaitable for the NEXT swap before completing the
    /// previous one, so a swap can never be lost or double-set. Runs under <c>_observationLock</c> — the
    /// same lock <see cref="SnapshotForObservation"/> reads under — and never nests another lock, so it
    /// cannot deadlock with the lifecycle lock.
    /// </summary>
    /// <param name="replacement">The replacement instance to hand active observers, or <c>null</c> to
    /// signal "no replacement / teardown" so observers unblock and stop.</param>
    public void SignalAgentReplaced(IMultiTurnAgent? replacement)
    {
        lock (_observationLock)
        {
            _restartInProgress = false;
            SignalAgentReplacedLocked(replacement);
        }
    }

    // Assumes _observationLock is held. Installs a fresh awaitable for the NEXT swap, then completes the
    // previous one with the given replacement (RunContinuationsAsynchronously so no observer continuation
    // runs inline under a restart/dispose path).
    private void SignalAgentReplacedLocked(IMultiTurnAgent? replacement)
    {
        var previous = Interlocked.Exchange(
            ref _agentReplaced,
            new TaskCompletionSource<IMultiTurnAgent?>(TaskCreationOptions.RunContinuationsAsynchronously)
        );
        _ = previous.TrySetResult(replacement);
    }
}

/// <summary>
/// Idempotent, per-gate-acquisition-"epoch" release guard for the manager's shared
/// concurrency <see cref="SemaphoreSlim"/>. Every successful <c>_concurrencyGate.WaitAsync</c>
/// call - the original spawn, or a later restart via <c>RestartRunAsync</c> against the SAME,
/// reused <see cref="SubAgentState"/> - gets its own fresh <see cref="GateReleaseGuard"/>
/// instance, created immediately after the acquisition succeeds and threaded explicitly through
/// to both the monitor task and the acquiring method's own failure-cleanup path. Whichever of
/// the two notices the run's end first calls <see cref="ReleaseOnce"/>; the other's call is then
/// a safe no-op.
/// <para>
/// A single flag/field stored directly on the long-lived <see cref="SubAgentState"/> (reset in
/// place for each new epoch) cannot serve this role: <c>RestartRunAsync</c> cancels the previous
/// epoch's monitor but does not wait for its <c>finally</c> block to run before resetting the
/// shared flag and starting the next epoch's monitor, so the previous epoch's still-in-flight
/// release can fire AFTER the flag was reset for the new epoch - silently consuming the new
/// epoch's only legitimate release as a spurious extra one. A fresh, independent instance per
/// epoch makes that impossible: each epoch's monitor and cleanup path close over their own
/// object, so a late release from an old epoch can never be mistaken for a new epoch's release.
/// </para>
/// </summary>
internal sealed class GateReleaseGuard
{
    private int _released;

    internal async Task AcquireIfReleasedAsync(SemaphoreSlim gate, CancellationToken ct)
    {
        if (Volatile.Read(ref _released) == 0)
        {
            return;
        }

        await gate.WaitAsync(ct);
        if (Interlocked.CompareExchange(ref _released, 0, 1) != 1)
        {
            _ = gate.Release();
            ct.ThrowIfCancellationRequested();
            return;
        }

        if (ct.IsCancellationRequested)
        {
            ReleaseOnce(gate);
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Releases <paramref name="gate"/> exactly once for this guard's epoch. Over-releasing a
    /// <see cref="SemaphoreSlim"/> corrupts its count - it can throw
    /// <see cref="SemaphoreFullException"/> and, short of that, silently lets more than
    /// MaxConcurrentSubAgents run concurrently.
    /// </summary>
    public void ReleaseOnce(SemaphoreSlim gate)
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _ = gate.Release();
        }
    }
}
