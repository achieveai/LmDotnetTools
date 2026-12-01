using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmMultiTurn.ClientTools;
using AchieveAi.LmDotnetTools.LmMultiTurn.Collaboration;
using AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.UsageAccounting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;

/// <summary>
/// Read-only, point-in-time snapshot of a single registered sub-agent, for presentation seams
/// (e.g. a UI listing children before resolving one for subscription). Carries no live handles and
/// is safe to hand to callers outside the SubAgents module.
/// </summary>
/// <param name="AgentId">Stable id of the sub-agent.</param>
/// <param name="Name">Optional caller-supplied name, or null if none was provided at spawn.</param>
/// <param name="TemplateName">Name of the template the sub-agent was spawned from.</param>
/// <param name="Task">The task the sub-agent was spawned with.</param>
/// <param name="Status">Lifecycle status at the moment the snapshot was taken.</param>
/// <param name="ThreadId">The sub-agent's conversation thread id.</param>
/// <param name="LastActivityUtc">Timestamp of the newest buffered turn, or null when no turn has
/// been recorded yet.</param>
/// <param name="TerminalAtUtc">UTC instant the sub-agent reached a terminal status, captured once at transition.</param>
/// <param name="EffectiveModelId">Concrete model selected after applying spawn, template, and parent precedence.</param>
/// <param name="EffectiveModelIntelligence">Tier that selected the model, or null for non-tier selection.</param>
/// <param name="ModelSelectionSource">Stable label identifying the winning selection input.</param>
/// <param name="RequestedReasoningEffort">Normalized effort requested before provider capability shaping.</param>
/// <param name="ShapedReasoningEffort">Effort placed on the provider request, or null when omitted.</param>
/// <param name="FailureCode">Machine-readable reason of the run that ended in <see cref="SubAgentStatus.Error"/>, when
/// the failure had one (<see cref="Messages.RunCompletedMessage.ErrorCode"/>); null otherwise.</param>
public sealed record SubAgentSnapshot(
    string AgentId,
    string? Name,
    string TemplateName,
    string Task,
    SubAgentStatus Status,
    string ThreadId,
    DateTimeOffset? LastActivityUtc,
    DateTimeOffset? TerminalAtUtc = null,
    string? EffectiveModelId = null,
    int? EffectiveModelIntelligence = null,
    string ModelSelectionSource = "unknown",
    string? RequestedReasoningEffort = null,
    string? ShapedReasoningEffort = null,
    string? FailureCode = null
);

/// <summary>Final model and reasoning-routing decision captured when a sub-agent provider is built.</summary>
public sealed record SubAgentModelRouting(
    string? EffectiveModelId,
    int? EffectiveModelIntelligence,
    string SelectionSource,
    string? RequestedReasoningEffort = null,
    string? ShapedReasoningEffort = null
);

/// <summary>
/// Manages sub-agent lifecycle: spawning, monitoring, resuming, and disposal.
/// Coordinates concurrency and relays completion results back to the parent agent.
/// </summary>
public sealed class SubAgentManager : IAsyncDisposable
{
    private readonly IMultiTurnAgent _parentAgent;

    // The parent-derived inputs to a spawn. Not readonly because the owning loop can be moved onto
    // another model and tool surface in place (see UpdateParentConfiguration); the parent AGENT never
    // changes, so nothing already spawned is affected.
    private string? _parentModelId;
    private int? _parentMaxToken;
    private IReadOnlyList<FunctionContract> _parentContracts;
    private IDictionary<string, ToolHandler> _parentHandlers;

    /// <summary>
    /// Every tool name the parent exposes, in contract order. This is the roster an <c>add_tools</c>
    /// <c>"*"</c> expands to, and the roster the remove-tools diagnostic re-runs its resolution
    /// against — both of which must see the IDENTICAL list or the two resolutions could disagree
    /// about what "before removal" contained.
    /// </summary>
    private string[] _parentToolNames;

    /// <summary>
    /// <see cref="_parentToolNames"/> as an ordinal set, so deciding whether an <c>add_tools</c> or
    /// <c>remove_tools</c> entry names a real parent tool is a lookup rather than a scan of the whole
    /// contract list per requested tool.
    /// </summary>
    /// <remarks>
    /// Deliberately the FULL surface, not the inheritable half: an entry naming <c>AskUserQuestion</c>
    /// matched a tool the parent really has, so it is not the typo that
    /// <see cref="SpawnCapabilityRecord.UnmatchedAddTools"/> reports, even though the child never
    /// inherits the parent's copy. <see cref="_inheritableToolCount"/> is the other, narrower count.
    /// </remarks>
    private HashSet<string> _parentToolNameSet;

    /// <summary>
    /// The inheritable half of the parent's surface. #638 F-002: AskUserQuestion/NotifyClient can
    /// never be inherited, so counting them both overstated the loss and let the empty-toolset signal
    /// fire on a parent from which nothing was inheritable in the first place.
    /// </summary>
    private int _inheritableToolCount;
    private SubAgentOptions _options;

    /// <summary>
    /// The options handed to each spawned child's own loop: this manager's options minus the spawn
    /// authority that belongs to THIS level only. Computed once because it is the same for every child.
    /// </summary>
    private readonly MutableSubAgentTemplateSource _source;
    private readonly ILogger _logger;
    private readonly MultiTurnLifecycleServices _lifecycleServices;

    // Optional root-conversation usage sink. When set, every UsageMessage a sub-agent (or workflow
    // task — same relay path) emits is folded into the root conversation's usage total (issue #196).
    // Null keeps the historical behaviour (descendant usage not aggregated).
    private readonly IUsageSink? _usageSink;

    // Optional durable-persist callback invoked after a descendant observation, so late/background
    // descendant usage is persisted immediately instead of waiting for a future primary usage event.
    private readonly Func<Task>? _persistUsageAsync;

    // Root-conversation delivery target for a descendant's parked AskUserQuestion (#246). Always
    // non-null — MultiTurnAgentLoop resolves a default (its own DeliverClientNotificationAsync) before
    // constructing this manager, so every level has a live delegate to call, whether it points at
    // itself (this manager's owner IS the root) or was threaded through from further up.
    private readonly Func<NotifyMessage, CancellationToken, ValueTask> _descendantQuestionSink;

    /// <summary>
    /// TEST-ONLY seam, fired in the run monitor immediately before a <see cref="RunCompletedMessage"/>
    /// is classified — that is, before <see cref="HasPendingAskUserQuestionAsync"/> is awaited. Null in
    /// production, where the only cost is a null check per completion.
    /// </summary>
    /// <remarks>
    /// The #262 race is defined entirely by what happens INSIDE this window: an answer that lands here
    /// empties the loop's deferred-call registry before the probe reads it, so the probe reports "no
    /// question pending" for a run that very much did park one. A test cannot reach that ordering from
    /// outside — resolving as soon as the call is visible loses the race almost every time, because the
    /// registry is populated before the deferred placeholder is even published, leaving the monitor free
    /// to classify first. Such a test passes for the wrong reason and proves nothing about the bug it
    /// names. Answering inside this hook makes the dangerous ordering the only one that can occur.
    /// </remarks>
    internal Func<SubAgentState, RunCompletedMessage, Task>? BeforeClassifyingRunCompletionForTest;

    /// <summary>
    /// TEST-ONLY seam, fired in the run monitor after a <see cref="RunCompletedMessage"/> has settled the
    /// run and released the run-transition gate, but before its completion side effects run. Null in
    /// production. A child paused here is already terminal yet still owes its parent its answer, so it
    /// must not be released or unloaded (#830); from outside, that window is too short to hit.
    /// </summary>
    internal Func<SubAgentState, RunCompletedMessage, Task>? AfterSettlingRunCompletionForTest;

    /// <summary>
    /// TEST-ONLY seam, fired in an idle release (#830) after the child's loop is disposed and before its
    /// stand-in is installed. Null in production. A viewer whose stream that dispose ended decides here
    /// whether to wait for a rebuilt loop, with only the release's restart signal to go on; from outside,
    /// the stand-in's install almost always lands first.
    /// </summary>
    internal Func<SubAgentState, Task>? AfterReleaseDisposeForTest;

    /// <summary>
    /// TEST-ONLY seam, fired by <see cref="SubscribeToAgentAcrossRestartsAsync"/> with what it decided
    /// when the instance it followed ended its stream. Null in production.
    /// </summary>
    internal Action<ObservationContinuation>? ObservationDecidedForTest;

    /// <summary>
    /// Ceiling for awaiting a background task this manager no longer wants to wait on unboundedly
    /// (#373, widened in the #396 review pass): <see cref="DisposeAsync"/>'s per-agent teardown loop
    /// (RunTask/MonitorTask, and the spawn pump itself), and <see cref="CleanupFailedSpawnAsync"/>'s
    /// own RunTask/MonitorTask awaits when a spawn fails after both were already started. Every one of
    /// those awaits is preceded by a cancellation request against the same task (<c>Cts.CancelAsync()</c>
    /// plus, on the dispose path, a bounded <c>StopAsync(5s)</c>), so in the healthy case the task is
    /// already complete by the time this ceiling applies -- it exists for the case where a task ignores
    /// its token, so a stuck background task degrades the caller into a logged warning instead of
    /// hanging forever, and every real host process behind it along with it. See
    /// <see cref="AwaitBoundedTaskAsync"/>.
    /// </summary>
    private static readonly TimeSpan PerAgentBackgroundTaskDisposeCeiling = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, SubAgentState> _agents = new();

    // OrdinalIgnoreCase, deliberately the same rule as AgentCollaborationDirectory's _byName. The
    // two grant paths agree by design (see GrantLegacyName), and applying the comparer to only one
    // of them would make the name an agent is given depend on whether collaboration is switched on.
    private readonly ConcurrentDictionary<string, string> _namesToIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _concurrencyGate;
    private int _disposeStarted;

    // Set by TryQuiesce once the pool has decided to unload this conversation (#830): from then on no
    // message or spawn is accepted, as the disposal that follows would refuse them. _messagesInFlight
    // and _spawnsStarting (queued spawns the pump has dequeued but not yet registered) count the work
    // TryQuiesce must wait out. All guarded by _spawnQueue.
    private bool _quiesced;
    private int _messagesInFlight;
    private int _spawnsStarting;

    // Defer-queue for spawns that arrive when the concurrency pool is full: rather than REJECTING a
    // spawn with "Max concurrent reached", SpawnAsync enqueues it here and a single background pump
    // (_pumpTask) starts each queued spawn FIFO as a permit frees. _queueSignal counts pending items so
    // the pump parks (no busy-wait) until there is work; _pumpCts ends the pump at manager disposal.
    // Enqueue never holds a permit, so a permit-holding parent can never deadlock waiting on a child's
    // permit — the deadlock the old 5s-timeout valve guarded against cannot arise here (each loop owns
    // its own manager + gate, so this gate never has a permit-holder blocked awaiting itself).
    private readonly ConcurrentQueue<QueuedSpawn> _spawnQueue = new();
    private readonly ConcurrentDictionary<string, QueuedSpawn> _queuedSpawns = new();
    private readonly ConcurrentDictionary<string, string> _queuedNamesToIds = new();
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly Task _pumpTask;

    // Owned providers whose terminal disposal failed AND whose in-restart retry also failed: the state's
    // OwnedProviderAgent slot is about to be overwritten by the replacement, so their handle is retained
    // here for a best-effort final dispose at manager teardown rather than being silently abandoned.
    private readonly ConcurrentBag<IStreamingAgent> _abandonedProviders = [];

    /// <summary>
    /// Test-only seam: when set, <see cref="CreateSubAgentAsync"/> returns this factory's
    /// <see cref="IMultiTurnAgent"/> instead of building a real <see cref="MultiTurnAgentLoop"/>,
    /// so a unit test can substitute a fake agent (e.g. one whose <c>SubscribeAsync</c> throws a
    /// non-cancellation exception) while still going through the real <see cref="SpawnAsync"/>/
    /// <see cref="MonitorSubAgentAsync"/> plumbing (real gate acquisition, real monitor task).
    /// That is needed to exercise <see cref="MonitorSubAgentAsync"/>'s defensive terminal
    /// <c>catch (Exception)</c> path: every exception a real turn execution raises is already
    /// caught by <see cref="MultiTurnAgentLoop"/>'s own per-run try/catch and surfaces as a normal
    /// <c>RunCompletedMessage(IsError: true)</c>, which the (already-correct) error branch of
    /// <see cref="HandleRunCompletionAsync"/> resolves - so that path can't organically reach the
    /// monitor's own terminal catch. Null (the default) preserves normal production behavior;
    /// production code never sets this.
    /// </summary>
    internal Func<string, SubAgentTemplate, IMultiTurnAgent>? TestAgentFactoryOverride { get; set; }

    /// <summary>
    /// Test-only companion to <see cref="TestAgentFactoryOverride"/>: when set, supplies the OWNED
    /// provider agent returned alongside the fake loop, so a unit test can exercise the real
    /// owned-provider disposal lifecycle (completion disposal, pending-message deferral, restart
    /// recreation) that the plain <see cref="TestAgentFactoryOverride"/> path — which returns a null
    /// owned provider — cannot. Null (the default) keeps the fake loop's owned provider null.
    /// </summary>
    internal Func<string, SubAgentTemplate, IStreamingAgent?>? TestOwnedProviderOverride { get; set; }

    /// <summary>
    /// Test-only companion to <see cref="TestAgentFactoryOverride"/> supplying the child's conversation store.
    /// </summary>
    internal Func<string, SubAgentTemplate, IConversationStore?>? TestConversationStoreOverride { get; set; }

    /// <summary>Metadata key on the ROOT thread holding the next sub-agent ordinal (#705).</summary>
    internal const string NextOrdinalProperty = SubAgentOrdinalAllocator.NextOrdinalProperty;

    /// <summary>
    /// The options a child's own loop (and therefore its own manager) is built on — exposed so a test
    /// can stand up a nested manager exactly the way a spawned child would.
    /// </summary>
    internal SubAgentOptions ChildOptions { get; private set; }

    /// <summary>Test-only barrier immediately before the shutdown-serialized registration commit.</summary>
    internal Func<Task>? TestBeforeAgentRegistrationAsync { get; set; }

    /// <summary>
    /// Test-only override for <see cref="PerAgentBackgroundTaskDisposeCeiling"/> (#373), so a test can
    /// prove the ceiling actually bounds <see cref="DisposeAsync"/> without paying its full production
    /// value. Null (the default) keeps the production ceiling.
    /// </summary>
    internal TimeSpan? TestPerAgentBackgroundTaskDisposeCeiling { get; set; }

    /// <summary>
    /// The <see cref="SubAgentSnapshot.FailureCode"/> that <see cref="DisposeAsync"/> stamps on a child
    /// still running at disposal. Defaults to <see cref="SubAgentFailureCodes.HostShutdown"/>; a host
    /// that disposes this manager for another reason sets it first, so the child says why it stopped
    /// (e.g. <see cref="SubAgentFailureCodes.ParentRecreated"/> when the parent's agent is replaced).
    /// </summary>
    public string ShutdownFailureCode { get; set; } = SubAgentFailureCodes.HostShutdown;

    /// <summary>
    /// The parent agent's handle on the collaboration, or null when collaboration is off. Null is the
    /// feature gate: every collaboration branch in this manager is skipped and the legacy behaviour —
    /// per-manager limits only, one ordinary nesting level, no directory — is unchanged.
    /// </summary>
    public AgentCollaborationSetup? Collaboration { get; }

    /// <summary>
    /// Opt-in per-input completion boundary. The owner assigns it before starting an input;
    /// each asynchronous transition captures this instance rather than reading a later input's gate.
    /// </summary>
    public FinalReportCompletionGate? FinalReportGate { get; set; }

    /// <summary>
    /// Reads only in-memory child state. Call while the completion gate excludes new reservations;
    /// transitions across the queue, run, and relay boundaries hold reservations separately.
    /// </summary>
    public bool HasPendingFinalReportWork()
    {
        if (!_queuedSpawns.IsEmpty)
        {
            return true;
        }

        foreach (var state in _agents.Values)
        {
            if (!IsTerminal(state.Status))
            {
                return true;
            }

            if (state.Agent is MultiTurnAgentLoop childLoop)
            {
                // A terminal child can already have an accepted next-turn input whose run
                // has not yet reached AdmitRunAsync. Its status alone misses that interval.
                if (childLoop.HasPendingLoopWork || childLoop.SubAgentManager?.HasPendingFinalReportWork() == true)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The parent's prompt-caching mode, inherited by sub-agents whose template leaves it
    /// <see cref="PromptCachingMode.Off" /> (see <c>ResolveSubAgentOptions</c>) — without it a delegate
    /// re-bills its whole history as uncached input on every model call. An inherited
    /// <see cref="PromptCachingMode.AutoOneHour" /> parent gives its sub-agents 5 minutes
    /// (<see cref="PromptCachingMode.Auto" />): a delegate is short-lived, so the 1-hour write premium would not be
    /// repaid. A template that sets <see cref="PromptCachingMode.AutoOneHour" /> itself keeps it.
    /// </summary>
    /// <remarks>
    /// An init property rather than a constructor parameter on purpose: this type ships in a NuGet package,
    /// and an optional parameter is still part of the CLR constructor signature, so appending one would
    /// break already-compiled callers with a <see cref="MissingMethodException" />. A second constructor
    /// overload would make legacy source calls that omit optional arguments ambiguous.
    /// <c>SubAgentManagerPublicSurfaceTests</c> pins the published constructor shape.
    /// </remarks>
    public PromptCachingMode ParentPromptCaching
    {
        get => _parentPromptCaching;
        init => _parentPromptCaching = value;
    }

    // Backing field for ParentPromptCaching, so UpdateParentConfiguration can replace it without the
    // property growing a public setter it has never had.
    private PromptCachingMode _parentPromptCaching;

    /// <summary>
    /// Host hook told when a descendant's <c>AskUserQuestion</c> parks or settles, or null when the
    /// host wired none. Already scoped to the parent loop's thread by whoever set it; this level only
    /// adds the child's display name at spawn time, so the host learns WHICH agent is asking without
    /// the child loop having to know the name it was given.
    /// </summary>
    /// <remarks>
    /// Internal and settable rather than a public init property, because the only thing that sets it is
    /// <see cref="MultiTurnAgentLoop.PendingQuestionObserver"/>, and a loop builds its manager inside
    /// its own constructor — before any of its init accessors have run. Not a constructor parameter for
    /// the reason <see cref="ParentPromptCaching"/> documents. Read at spawn time, so assigning it
    /// after construction is what the design expects rather than a race.
    /// </remarks>
    internal IPendingQuestionObserver? PendingQuestionObserver { get; set; }

    /// <summary>
    /// Per-agent admission bookkeeping, keyed by agent id.
    /// </summary>
    /// <remarks>
    /// Kept beside the spawn rather than threaded through <see cref="StartWithHeldPermitAsync"/>,
    /// <see cref="QueuedSpawn"/>, and <see cref="SubAgentState"/> because the inline path, the defer
    /// queue, and the restart path all need the same two values at different times, and every one of
    /// them already knows the agent id. Holds an entry for EVERY admitted sub-agent, collaboration on
    /// or off, so the one retirement path accounts for both ceilings.
    /// </remarks>
    private readonly ConcurrentDictionary<string, SubAgentAdmission> _admissions = new(StringComparer.Ordinal);

    /// <summary>
    /// The ceiling on sub-agents this manager keeps admitted at once, used only when collaboration is
    /// OFF (see <see cref="SubAgentOptions.MaxRetainedSubAgents"/>).
    /// </summary>
    /// <remarks>
    /// Under collaboration the root-wide <c>MaxTotalAgents</c> limiter is the binding bound and this one
    /// would only duplicate it less accurately — a hierarchy shares the root's budget, not one manager's.
    /// Without collaboration nothing else is total: <see cref="_concurrencyGate"/> bounds simultaneous
    /// runs and a completion hands its permit straight back, while the completed child keeps its loop and
    /// owned provider alive for a warm follow-up. This limiter is what makes that retention finite. It
    /// refuses; it never evicts, so no admitted child is torn down to make room for a new one.
    /// </remarks>
    private readonly AgentCapacityLimiter _retainedAgents;

    /// <summary>
    /// The ordinal sequence (#705) for the ROOT conversation this manager belongs to — created here at the
    /// root, inherited by every descendant's manager through <see cref="ChildOptions"/>.
    /// </summary>
    private readonly SubAgentOrdinalAllocator _ordinals;

    /// <summary>
    /// What admission granted a spawn: its capacity slot, and — under collaboration — the child's own
    /// handle. <see cref="Child"/> is null exactly when collaboration is off, which is also what says the
    /// lease came from <see cref="_retainedAgents"/> rather than from the collaboration directory.
    /// </summary>
    private sealed record SubAgentAdmission(AgentCollaborationSetup? Child, AgentCapacityLease Lease);

    /// <summary>
    /// The child's handle on the collaboration, or null when collaboration is off or the id is unknown.
    /// </summary>
    internal AgentCollaborationSetup? GetChildCollaboration(string agentId) =>
        _admissions.TryGetValue(agentId, out var admission) ? admission.Child : null;

    /// <summary>
    /// Admits a spawn against whichever total ceiling governs this manager, reserving its capacity slot
    /// — and, under collaboration, publishing it in the directory so it is addressable from the moment
    /// the spawn is accepted.
    /// </summary>
    /// <remarks>
    /// Registration happens HERE rather than in the child's own loop because the directory takes an
    /// agent's endpoint at registration time, and only this manager can deliver into a sub-agent whose
    /// lifecycle it owns. With collaboration off there is no directory, but there is still a ceiling:
    /// <see cref="_retainedAgents"/>, which bounds how many warm runtimes this manager keeps alive.
    /// Either way the slot is charged ONCE per agent identity and returned only by
    /// <see cref="RetireAgent"/>, so resuming an already-admitted child costs nothing.
    /// </remarks>
    /// <returns>
    /// The name the agent was actually GRANTED. Under collaboration the directory owns that decision —
    /// it suffixes a name another agent already answers to — and every later use of the name has to
    /// adopt its answer, or the child's identity preamble, its spawn receipt and its directory row
    /// would each name it differently.
    /// </returns>
    /// <exception cref="SubAgentCollaborationException">The spawn was refused.</exception>
    private string AdmitAgent(
        string agentId,
        string effectiveName,
        string templateName,
        SubAgentTemplate template,
        string? role,
        string? description
    )
    {
        if (Collaboration is not { } parent)
        {
            // No collaboration, so no directory, no depth rule, and no role/description contract — but
            // the same finiteness obligation. Refuse rather than evict: an admitted sub-agent keeps its
            // history and its ability to resume, and the caller is told exactly what to do instead.
            var retainedLease =
                _retainedAgents.TryAcquire(agentId)
                ?? throw new SubAgentCollaborationException(
                    SubAgentCollaborationFailureCodes.CapacityExhausted,
                    $"This agent already holds its maximum of {_retainedAgents.Capacity} sub-agents. "
                        + "Finished sub-agents stay addressable, so send a follow-up message to an "
                        + "existing one instead of spawning another."
                );

            // No directory to arbitrate, so the legacy name map decides — by the same rule, so a host
            // that turns collaboration on or off does not get a different collision policy.
            _admissions[agentId] = new SubAgentAdmission(Child: null, retainedLease);
            return GrantLegacyName(effectiveName, agentId);
        }

        if (!parent.CanDelegate)
        {
            throw new SubAgentCollaborationException(
                SubAgentCollaborationFailureCodes.DepthLimit,
                $"Maximum delegation depth ({parent.Options.MaxDelegationDepth}) reached. "
                    + "This agent cannot spawn sub-agents; do the work itself or report back."
            );
        }

        // Precedence, strongest first. (1) A role-fixed template owns its own label so a spawning LLM
        // cannot relabel it into something the directory would then advertise inaccurately to every other
        // agent. (2) A host that authored the delegation — a workflow controller spawning a defined task —
        // supplies trusted metadata, so the directory describes what was actually delegated rather than
        // what the tool-calling model chose to type. (3) Otherwise the caller-supplied values stand.
        // A conflicting caller role for a fixed template is rejected instead of silently discarded.
        var trusted = _options.SpawnMetadataResolver?.Invoke(effectiveName);
        var roleIsFixed = template.RoleMode == SubAgentRoleMode.Fixed;
        if (
            roleIsFixed
            && trusted is null
            && !string.IsNullOrWhiteSpace(role)
            && !string.Equals(role, template.Role, StringComparison.Ordinal)
        )
        {
            throw new SubAgentCollaborationException(
                SubAgentCollaborationFailureCodes.InvalidRole,
                $"Template '{templateName}' pins its own role and cannot be relabelled. "
                    + "Omit the 'role' parameter, or spawn from a template that allows one."
            );
        }

        var effectiveRole = roleIsFixed ? template.Role : trusted?.Role ?? role;
        if (string.IsNullOrWhiteSpace(effectiveRole))
        {
            throw new SubAgentCollaborationException(
                SubAgentCollaborationFailureCodes.InvalidRole,
                roleIsFixed
                    ? $"Template '{templateName}' pins its own role but declares none."
                    : "The 'role' parameter is required while collaboration is enabled."
            );
        }

        var effectiveDescription = trusted?.Description ?? description;
        if (string.IsNullOrWhiteSpace(effectiveDescription))
        {
            throw new SubAgentCollaborationException(
                SubAgentCollaborationFailureCodes.InvalidDescription,
                "The 'description' parameter is required while collaboration is enabled: other agents "
                    + "use it to decide whether to contact this one."
            );
        }

        AgentCollaborationContext childContext;
        try
        {
            // A spawn made BY a workflow controller is that workflow's delegate, not an ordinary sub-agent:
            // naming it accurately is what lets a roster tell workflow work apart from free delegation. The
            // depth arithmetic is unaffected — only the controller hop itself is delegation-free.
            var childKind =
                parent.Context.Kind == AgentKind.WorkflowController ? AgentKind.WorkflowDelegate : AgentKind.SubAgent;

            childContext = parent.Context.CreateChild(agentId, childKind, effectiveRole, effectiveDescription);
        }
        catch (ArgumentException ex)
        {
            // Length/shape rejection. The exception text describes the BOUND, never the value, so it is
            // safe to hand back to the caller verbatim.
            throw new SubAgentCollaborationException(SubAgentCollaborationFailureCodes.InvalidMetadata, ex.Message);
        }

        var lease =
            parent.Directory.TryAcquireCapacity(agentId)
            ?? throw new SubAgentCollaborationException(
                SubAgentCollaborationFailureCodes.CapacityExhausted,
                $"This collaboration already holds its maximum of {parent.Options.MaxTotalAgents} "
                    + "agents. Wait for one to finish before spawning another."
            );

        var registration = parent.Directory.TryRegister(
            childContext,
            effectiveName,
            AgentCollaborationStatuses.Queued,
            new SubAgentWriteEndpoint(this, agentId),
            readEndpoint: null,
            agentType: templateName
        );

        if (!registration.Succeeded)
        {
            _ = lease.Release();
            throw new SubAgentCollaborationException(
                registration.FailureCode ?? SubAgentCollaborationFailureCodes.RegistrationFailed,
                $"The collaboration refused this sub-agent ({registration.FailureCode})."
            );
        }

        // The directory's answer, not the request: a suffixed child must be told the name it will
        // actually answer to, because this handle is what composes its identity preamble.
        var grantedName = registration.Entry!.Name;
        _admissions[agentId] = new SubAgentAdmission(parent.ForChild(childContext, grantedName), lease);
        return grantedName;
    }

    /// <summary>
    /// Publishes a lifecycle transition to the directory so a collaboration-wide listing agrees with
    /// this manager's own observation surface. No-op when collaboration is off.
    /// </summary>
    private void SyncCollaborationStatus(string agentId, string status)
    {
        if (Collaboration is { } parent && _admissions.ContainsKey(agentId))
        {
            _ = parent.Directory.TryUpdateStatus(agentId, status);
        }
    }

    /// <summary>The directory's word for a finished status; anything not finished reads as stopped.</summary>
    private static string ToCollaborationStatus(SubAgentStatus status) =>
        status switch
        {
            SubAgentStatus.Completed => AgentCollaborationStatuses.Completed,
            SubAgentStatus.Error => AgentCollaborationStatuses.Error,
            _ => AgentCollaborationStatuses.Stopped,
        };

    /// <summary>
    /// Withdraws a sub-agent from admission and returns its capacity slot — to the collaboration when
    /// one is in play, otherwise to this manager's own retained-runtime ceiling.
    /// </summary>
    /// <remarks>
    /// Deliberately NOT called when a run merely finishes: a completed background sub-agent stays
    /// addressable (a later message restarts it) and keeps its loop alive, so it is still an admitted
    /// member and still occupies a slot. Retirement belongs to the points where the agent stops
    /// existing — failed spawn rollback, queued-spawn cancellation, and manager disposal. Idempotent,
    /// because those paths overlap.
    /// </remarks>
    private void RetireAgent(string agentId, string status)
    {
        if (!_admissions.TryRemove(agentId, out var admission))
        {
            return;
        }

        if (Collaboration is { } parent && admission.Child is not null)
        {
            // Retirement closes the obligations; telling their senders is what stops one of them waiting
            // on an answer that can no longer come. Not awaited: retirement runs on teardown paths that
            // are synchronous by contract, and the notification never throws.
            var abandoned = parent.Bundle.RetireAgent(agentId, status);
            ObserveTaskFault(parent.Bundle.NotifyAbandonedObligationsAsync(abandoned, agentId));
        }

        _ = admission.Lease.Release();
    }

    /// <summary>
    /// Hands back an admission whose agent never ran. Retirement would keep the directory entry and its
    /// name (so a later sender learns the agent FINISHED), which is right for an agent that existed; a
    /// spawn that threw before its first turn produced nothing anyone was told about, and keeping the
    /// reservation only suffixed the next spawn that asked for the same name.
    /// </summary>
    private void WithdrawAgent(string agentId)
    {
        if (!_admissions.TryRemove(agentId, out var admission))
        {
            return;
        }

        if (Collaboration is { } parent && admission.Child is not null)
        {
            var abandoned = parent.Bundle.WithdrawAgent(agentId);
            ObserveTaskFault(parent.Bundle.NotifyAbandonedObligationsAsync(abandoned, agentId));
        }

        _ = admission.Lease.Release();
    }

    /// <summary>
    /// A model-authored value made safe to sit inside a double-quoted attribute of the completion block.
    /// </summary>
    /// <remarks>
    /// Names are unvalidated model input. <c>SubAgentResultParser</c> correlates a completion by the FIRST
    /// <c>id="…"</c> it finds, so a name containing <c>" id="agent-9</c> would, unescaped, re-attribute the
    /// completion to another agent. Escaping the five characters that can end an attribute or open a tag
    /// keeps every value data; the id itself is minted here and needs none.
    /// </remarks>
    internal static string AttributeValue(string? value) =>
        (value ?? string.Empty)
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\r", "&#13;", StringComparison.Ordinal)
            .Replace("\n", "&#10;", StringComparison.Ordinal);

    public SubAgentManager(
        IMultiTurnAgent parentAgent,
        IReadOnlyList<FunctionContract> parentContracts,
        IDictionary<string, ToolHandler> parentHandlers,
        SubAgentOptions options,
        MutableSubAgentTemplateSource source,
        ILogger? logger = null,
        string? parentModelId = null,
        int? parentMaxToken = null,
        IUsageSink? usageSink = null,
        Func<Task>? persistUsageAsync = null,
        MultiTurnLifecycleServices? lifecycleServices = null,
        AgentCollaborationSetup? collaboration = null,
        Func<NotifyMessage, CancellationToken, ValueTask>? descendantQuestionSink = null
    )
    {
        ArgumentNullException.ThrowIfNull(parentAgent);
        ArgumentNullException.ThrowIfNull(parentContracts);
        ArgumentNullException.ThrowIfNull(parentHandlers);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(source);

        if (options.MaxConcurrentSubAgents <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentSubAgents must be greater than zero.");
        }

        if (options.MaxQueuedSubAgents < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxQueuedSubAgents cannot be negative.");
        }

        if (options.MaxRetainedSubAgents <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRetainedSubAgents must be greater than zero.");
        }

        // Checked here rather than where a spawned child builds its bounded output channel: that read
        // happens inside a live stream, so a misconfigured host would surface as a broken sub-agent run
        // instead of as bad configuration.
        if (options.OutputChannelCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "OutputChannelCapacity must be greater than zero.");
        }

        _parentAgent = parentAgent;
        AdoptParentToolSurface(parentContracts, parentHandlers);
        _options = options;
        _source = source;
        _logger = logger ?? NullLogger.Instance;
        // #705: one ordinal sequence per ROOT conversation. A root manager (no inherited allocator) starts
        // it, keyed by its own parent's thread and persisted on that thread's metadata; a child's manager
        // receives the root's instance through the options its loop was built on, so a grandchild is
        // agent-N in the same sequence as its uncle. Under collaboration the sequence is ALSO parked on
        // the root-owned bundle, so a manager that reaches the same collaboration by any other route (a
        // manager rebuilt for the same root, a child's manager built from scratch) still shares it — the
        // directory rejects a duplicate id, so two sequences on one collaboration would fail spawns.
        _ordinals =
            options.OrdinalAllocator
            ?? collaboration?.Bundle.GetOrCreateOrdinals(CreateRootOrdinals)
            ?? CreateRootOrdinals();

        SubAgentOrdinalAllocator CreateRootOrdinals() =>
            new(parentAgent.ThreadId, ResolveOrdinalStore(options, parentAgent.ThreadId), _logger);
        ChildOptions = options.ForChildLoop() with { OrdinalAllocator = _ordinals };
        _usageSink = usageSink;
        _persistUsageAsync = persistUsageAsync;
        // The parent's model, inherited by sub-agents whose template/override sets none (see
        // ResolveSubAgentOptions). Null when the parent has no model (e.g. CLI-backed parents).
        _parentModelId = parentModelId;
        // The parent's effective per-turn output budget, inherited by sub-agents whose template sets
        // none — so a delegate gets the same headroom as the conversation that spawned it instead of the
        // provider's 4096 default that truncates tool-call JSON. Null when the parent carried no budget.
        _parentMaxToken = parentMaxToken;
        // The parent's lifecycle wiring, from which each child's bundle is derived at spawn time.
        _lifecycleServices = lifecycleServices ?? MultiTurnLifecycleServices.Disabled;
        // The parent agent's handle on the collaboration, when the host enabled one. Null keeps every
        // collaboration branch in this class inert, which is exactly today's behaviour.
        Collaboration = collaboration;
        // Fall back to a direct one-hop relay when no upstream root target was supplied.
        _descendantQuestionSink = descendantQuestionSink ?? RelayDescendantQuestionToParentAsync;
        _concurrencyGate = new SemaphoreSlim(options.MaxConcurrentSubAgents, options.MaxConcurrentSubAgents);

        // The retained-runtime ceiling, raised to MaxConcurrentSubAgents when a host configured the two
        // inconsistently. This is a deliberate, documented clamp rather than a silent rewrite of the
        // configured value: a ceiling below the concurrency gate would refuse spawns the gate would
        // admit, turning "how many may run at once" into a number the host cannot actually reach. See
        // SubAgentOptions.MaxRetainedSubAgents.
        _retainedAgents = new AgentCapacityLimiter(
            Math.Max(options.MaxRetainedSubAgents, options.MaxConcurrentSubAgents)
        );

        // Start the defer-queue pump. Its first action parks on _queueSignal (initialized above via its
        // field initializer), so this call returns to the ctor immediately without consuming a thread.
        _pumpTask = RunSpawnPumpAsync(_pumpCts.Token);
    }

    /// <summary>
    /// Takes the parent's tool surface and the three views derived from it, which are taken once per
    /// surface rather than rebuilt on every spawn. See the field docs for what each is for.
    /// </summary>
    [MemberNotNull(
        nameof(_parentContracts),
        nameof(_parentHandlers),
        nameof(_parentToolNames),
        nameof(_parentToolNameSet)
    )]
    private void AdoptParentToolSurface(
        IReadOnlyList<FunctionContract> parentContracts,
        IDictionary<string, ToolHandler> parentHandlers
    )
    {
        _parentContracts = parentContracts;
        _parentHandlers = parentHandlers;
        _parentToolNames = [.. parentContracts.Select(c => c.Name)];
        _parentToolNameSet = new HashSet<string>(_parentToolNames, StringComparer.Ordinal);
        _inheritableToolCount = parentContracts.Count(c => !IsNeverInheritedTool(c.Name));
    }

    /// <summary>
    /// Re-points the parent-derived inputs to a spawn after the owning loop was reconfigured onto a new
    /// mode or model in place (<see cref="IReconfigurableAgent"/>).
    /// </summary>
    /// <param name="parentContracts">The new inheritable tool snapshot, already filtered by the loop.</param>
    /// <param name="parentHandlers">Handlers matching <paramref name="parentContracts"/>.</param>
    /// <param name="parentModelId">The parent's new model, inherited by a child whose template sets none.</param>
    /// <param name="parentMaxToken">The parent's new per-turn output budget, inherited the same way.</param>
    /// <param name="parentPromptCaching">The parent's new caching mode, inherited the same way.</param>
    /// <param name="options">
    ///     The new mode's spawn configuration: provider factories, model catalog, required tools and the
    ///     rest of what a spawn resolves at spawn time. The capacities this manager was BUILT with (the
    ///     concurrency gate, the retained and queued limits, the ordinal sequence) are kept: they size
    ///     live state that a switch cannot resize. <see cref="ChildOptions"/> is re-derived from it too,
    ///     so a child spawned from now on hands ITS children the switched-to factories.
    /// </param>
    /// <remarks>
    /// <b>Future spawns only.</b> Every child already registered here — running, queued or terminal —
    /// keeps the model, budget and tools it was spawned with; a child's configuration is resolved once,
    /// at spawn time, and this changes nothing that has already been resolved. The parent AGENT is the
    /// same loop, so there is no re-parenting either: children keep relaying to the conversation they
    /// have always belonged to.
    /// <para>
    /// Called only from a loop that has just confirmed no run is in progress, so no new spawn can be
    /// requested concurrently. A spawn already sitting in the defer queue can start
    /// alongside this and read a mix of old and new values; it is bounded to that one child's inherited
    /// tool list, and the alternative — a lock on the spawn path for a once-per-mode-switch write —
    /// costs every spawn to protect a case the host cannot even reach.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    internal void UpdateParentConfiguration(
        IReadOnlyList<FunctionContract> parentContracts,
        IDictionary<string, ToolHandler> parentHandlers,
        string? parentModelId,
        int? parentMaxToken,
        PromptCachingMode parentPromptCaching,
        SubAgentOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(parentContracts);
        ArgumentNullException.ThrowIfNull(parentHandlers);
        ArgumentNullException.ThrowIfNull(options);

        AdoptParentToolSurface(parentContracts, parentHandlers);
        _parentModelId = parentModelId;
        _parentMaxToken = parentMaxToken;
        _parentPromptCaching = parentPromptCaching;
        _options = options with
        {
            MaxConcurrentSubAgents = _options.MaxConcurrentSubAgents,
            MaxRetainedSubAgents = _options.MaxRetainedSubAgents,
            MaxQueuedSubAgents = _options.MaxQueuedSubAgents,
            OrdinalAllocator = _options.OrdinalAllocator,
        };
        // The derived copy a child is built on, or a child spawned after the switch would still hand
        // its own children the pre-switch factories.
        ChildOptions = _options.ForChildLoop() with
        {
            OrdinalAllocator = _ordinals,
        };
    }

    /// <summary>
    /// Default <see cref="_descendantQuestionSink"/> when no upstream root target is supplied: injects
    /// the notification into this manager's own owning agent via <see cref="IMultiTurnAgent.SendAsync"/>.
    /// </summary>
    private async ValueTask RelayDescendantQuestionToParentAsync(NotifyMessage notify, CancellationToken ct)
    {
        _ = await _parentAgent.SendAsync([notify], ct: ct);
    }

    /// <summary>
    /// The concrete model ids a spawn's <c>model</c> override may name, surfaced to the <c>Agent</c> tool
    /// descriptor (<see cref="SubAgentToolProvider"/>) so the parent/controller LLM picks a real id
    /// instead of inventing one. Sourced from <see cref="SubAgentOptions.AvailableModelIds"/>; null/empty
    /// when the host supplied none.
    /// </summary>
    /// <summary>
    /// The opt-in measurement sink (#670), or null when the host did not ask for one. Exposed so
    /// <see cref="SubAgentToolProvider"/> can record the descriptor and directory-listing sizes it
    /// produces without being handed the options wholesale.
    /// </summary>
    internal SubAgentInstrumentation? Instrumentation => _options.Instrumentation;

    /// <summary>
    /// The templates this manager's <c>Agent</c> tool lists (<see cref="SubAgentOptions.ListedTemplates"/>, asked for
    /// this manager's parent thread), or null for every template. <see cref="SubAgentToolProvider"/> reads it once per
    /// build of its surface; the host returns the same instance until the list changes.
    /// </summary>
    internal TemplateListing? ListedTemplates => _options.ListedTemplates?.Invoke(_parentAgent.ThreadId);

    /// <summary>
    /// The usage ledger this manager relays descendant usage into, when the sink it was given is one —
    /// the owning loop's <c>UsageLedger</c>, which for a root loop is the conversation's single ledger.
    /// Exposed read-only so <see cref="SubAgentToolProvider"/> can render a per-agent VIEW of it in a
    /// detailed <c>GetAgents</c> listing. It is never written through this member; nothing here is a
    /// second ledger. Null when usage accounting is off or the sink is some other implementation.
    /// </summary>
    internal UsageLedger? UsageLedger => _usageSink as UsageLedger;

    internal IReadOnlyCollection<string>? AvailableModelIds => _options.AvailableModelIds;

    /// <summary>
    /// Host-supplied gate consulted at the <c>Agent</c> tool boundary (<see cref="SubAgentToolProvider"/>)
    /// before a spawn, mapping the spawn's <c>name</c> argument to null (allow) or a corrective message
    /// (reject). Sourced from <see cref="SubAgentOptions.SpawnNameGate"/>; null when the host supplied none.
    /// </summary>
    internal Func<string?, string?>? SpawnNameGate => _options.SpawnNameGate;

    /// <summary>Host authority for normalizing optional model selection on a named spawn.</summary>
    internal Func<string?, SubAgentSpawnModelSelection?>? SpawnModelSelectionResolver =>
        _options.SpawnModelSelectionResolver;

    /// <summary>The live template catalog used to canonicalize a requested sub-agent type.</summary>
    internal IReadOnlyDictionary<string, SubAgentTemplate> Templates => _source.Templates;

    /// <summary>Host authority for model selection keyed by a canonical sub-agent type.</summary>
    internal Func<string, SubAgentSpawnModelSelection?>? SpawnTypeModelSelectionResolver =>
        _options.SpawnTypeModelSelectionResolver;

    /// <summary>
    /// Spawn a new sub-agent from a named template.
    /// When <paramref name="runInBackground"/> is false (default), blocks until the
    /// sub-agent's run completes and returns its final answer as the result. When true,
    /// returns immediately with a JSON spawn receipt (agent id) and relays the eventual
    /// result to the parent as an injected message.
    /// </summary>
    public async Task<string> SpawnAsync(
        string templateName,
        string task,
        string? name = null,
        string? model = null,
        bool runInBackground = false,
        string[]? addTools = null,
        string[]? removeTools = null,
        CancellationToken ct = default,
        int? modelIntelligence = null,
        string? spawningToolCallId = null,
        string? role = null,
        string? description = null,
        string? modelSelectionSource = null
    )
    {
        var reportGate = FinalReportGate;
        using var reservation = reportGate?.ReserveWork();
        try
        {
            return await SpawnCoreAsync(
                templateName,
                task,
                name,
                model,
                runInBackground,
                addTools,
                removeTools,
                ct,
                modelIntelligence,
                spawningToolCallId,
                role,
                description,
                modelSelectionSource,
                reportGate
            );
        }
        catch (Exception ex)
        {
            if (ex is not ArgumentException and not SubAgentQueueFullException and not SubAgentCollaborationException)
            {
                reportGate?.Fail();
            }

            throw;
        }
    }

    private async Task<string> SpawnCoreAsync(
        string templateName,
        string task,
        string? name,
        string? model,
        bool runInBackground,
        string[]? addTools,
        string[]? removeTools,
        CancellationToken ct,
        int? modelIntelligence,
        string? spawningToolCallId,
        string? role,
        string? description,
        string? modelSelectionSource,
        FinalReportCompletionGate? reportGate
    )
    {
        // Snapshot the live source view so a concurrent TryRegister cannot make the
        // diagnostic Available list inconsistent with the lookup that produced template.
        var templates = _source.Templates;
        if (!TryResolveTemplateName(templateName, templates, out var resolvedName, out var suggestions))
        {
            // Ambiguous (several agents share the requested skill segment) vs genuinely unknown get
            // different, actionable messages so the caller (a controller/parent LLM) can self-correct
            // by re-calling with an EXACT name rather than collapsing to general-purpose. Both surface
            // as a recoverable {error} tool result (see SubAgentToolProvider.HandleAgentToolAsync).
            var message =
                suggestions.Count > 0
                    ? $"Ambiguous subagent_type '{templateName}'. It matches multiple agents: "
                        + $"{string.Join(", ", suggestions)}. Re-call Agent with one of these EXACT names."
                    : $"Unknown template '{templateName}'. " + $"Available: {string.Join(", ", templates.Keys)}";
            // No paramName: this message is surfaced verbatim to the calling LLM as a recoverable
            // tool error, so the ArgumentException "(Parameter 'templateName')" suffix is just noise.
            throw new ArgumentException(message);
        }

        // Resolution may have mapped a bare/mis-prefixed request onto the real registered key
        // (e.g. 'logging-review' -> 'debugging:logging-review'). Use the resolved key for the
        // lookup AND for every downstream record (state, receipts, relay) so telemetry and the
        // parent see the actual template that ran.
        if (!string.Equals(resolvedName, templateName, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "Resolved subagent_type '{Requested}' to registered template '{Resolved}' by name match",
                templateName,
                resolvedName
            );
        }

        templateName = resolvedName;
        var template = templates[resolvedName];

        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);

        // #705: the id IS the ordinal — agent-1, agent-2, … in spawn order under the ROOT conversation,
        // so a person can read it and the model can name it. The allocator is shared down the hierarchy
        // and persists its counter on the root thread, so a restart continues the sequence rather than
        // starting over. Cross-conversation uniqueness is the transcript thread id's job (see
        // SubAgentThreadIds), never the agent id's. Allocated AFTER the cheap rejections above so an
        // unknown template or a disposed manager never burns a number; a spawn the collaboration refuses
        // below still does (numbers are never reused), which keeps that gap rare rather than impossible.
        var ordinal = await _ordinals.AllocateAsync(ct);
        var agentId = SubAgentThreadIds.AgentIdFor(ordinal);
        var lineage = new AgentLineage
        {
            RootThreadId = _ordinals.RootThreadId,
            ParentThreadId = _parentAgent.ThreadId,
            ParentRunId = _parentAgent.CurrentRunId,
            SpawningToolCallId = spawningToolCallId,
            SubAgentId = agentId,
        };

        // Every spawned agent gets a human-readable handle. When the caller omits `name`
        // (a controller/loop that forgot, or a direct spawn), derive a readable one from the
        // resolved template and the ordinal, so the agent surfaces in telemetry - and as a
        // SendMessage target - as e.g. `reviewer-2`. An explicitly supplied name is always kept verbatim.
        var effectiveName = string.IsNullOrWhiteSpace(name) ? DeriveReadableName(templateName, ordinal) : name;

        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);

        // Admission to the collaboration happens BEFORE the concurrency permit and before the defer
        // queue: capacity and delegation depth are root-wide invariants, so a spawn that the
        // collaboration will not accept must never occupy a local slot or sit in the queue. No-op when
        // collaboration is off.
        // Adopted, not merely observed: the granted name is what the receipt reports and what the child
        // is told it is called, so a caller that reads the receipt can address it and be right.
        effectiveName = AdmitAgent(agentId, effectiveName, templateName, template, role, description);

        // Cap behaviour is DEFER-QUEUE, not reject: try to take a concurrency permit without blocking.
        // Wait(0) returns immediately whether or not a permit is free, so the historical hot path (a
        // permit is available -> run inline) is unchanged. Only the full-pool path differs: instead of
        // throwing "Max concurrent reached", the spawn is enqueued for the background pump below.
        if (_concurrencyGate.Wait(0))
        {
            // One independent release-guard instance for this gate-acquisition epoch (see
            // GateReleaseGuard) - shared between the spawn's own failure cleanup and the monitor task,
            // so whichever notices the run's end first is the one that actually releases the slot.
            var gateGuard = new GateReleaseGuard();
            var state = await StartWithHeldPermitAsync(
                agentId,
                effectiveName,
                templateName,
                template,
                task,
                model,
                addTools,
                removeTools,
                modelIntelligence,
                modelSelectionSource,
                lineage,
                runInBackground,
                gateGuard,
                ct,
                reportGate
            );

            // Past this point the monitor owns the concurrency gate; do not release it here.
            if (runInBackground)
            {
                // Nobody awaits the completion on the background path; observe any fault
                // so it never surfaces as an UnobservedTaskException.
                ObserveCompletionFaults(state);
                return SerializeSpawnReceipt(
                    agentId,
                    effectiveName,
                    templateName,
                    "spawned",
                    state.SpawnCapability,
                    state.EffectiveModelId
                );
            }

            // Synchronous: block until the run completes and return its final answer.
            // Parent relay is suppressed (NotifyParentOnCompletion=false) so the result
            // flows back only as this tool result, in the same parent turn.
            return await AwaitCompletionAsync(state, ct);
        }

        // Pool full: defer-queue. The spawn is ACCEPTED immediately (a stable handle) and the pump
        // starts it when a permit frees. A background spawn returns a "queued" receipt now and relays
        // its eventual result to the parent (NotifyParentOnCompletion); a foreground (blocking) spawn
        // waits for the pump to create+start the agent (StateReady) and then awaits its completion.
        // Registration and enqueue are serialized with disposal so a successful receipt can never name
        // work accepted after shutdown began.
        // Construction happens INSIDE the retire-on-error guard because it is not merely field
        // assignment: projecting the spawn capability REJECTS an impossible tool request (remove_tools
        // with no base set to remove from). Outside the guard that rejection would keep the
        // collaboration slot this spawn was just admitted to, shrinking the root-wide cap for good.
        QueuedSpawn queued;
        try
        {
            queued = new QueuedSpawn
            {
                AgentId = agentId,
                EffectiveName = effectiveName,
                TemplateName = templateName,
                Template = template,
                Task = task,
                Model = model,
                AddTools = addTools,
                RemoveTools = removeTools,
                ModelIntelligence = modelIntelligence,
                ModelSelectionSource = modelSelectionSource,
                Lineage = lineage,
                RunInBackground = runInBackground,
                CallerCancellation = runInBackground ? CancellationToken.None : ct,
                FinalReportGate = reportGate,
                SpawnCapability = ProjectSpawnCapability(template, addTools, removeTools, model),
            };

            lock (_spawnQueue)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0 || _quiesced, this);
                if (_queuedSpawns.Count >= _options.MaxQueuedSubAgents)
                {
                    throw new SubAgentQueueFullException(_options.MaxQueuedSubAgents);
                }

                _spawnQueue.Enqueue(queued);
                _queuedSpawns[agentId] = queued;
                _queuedNamesToIds[effectiveName] = agentId;
                _ = _queueSignal.Release();
            }
        }
        catch
        {
            // The spawn never reached the queue, so nothing downstream will ever retire it. Give the
            // collaboration its slot back here or the cap leaks one agent per rejected spawn — and give
            // its name back too: withdrawn, not retired, because no receipt ever named this agent and a
            // retained binding would only suffix the caller's retry (see WithdrawAgent).
            WithdrawAgent(agentId);
            ReleaseNameClaim(effectiveName, agentId);
            throw;
        }

        _logger.LogInformation(
            "Sub-agent pool full ({Max} in flight); queued spawn {AgentId} from template {Template} "
                + "(background={Background}). It will start when a slot frees.",
            _options.MaxConcurrentSubAgents,
            agentId,
            templateName,
            runInBackground
        );

        if (runInBackground)
        {
            // The background caller returns now with a "queued" receipt and never awaits StateReady, so
            // observe a potential start-failure fault on it to avoid an UnobservedTaskException.
            ObserveTaskFault(queued.StateReady.Task);
            return SerializeSpawnReceipt(
                agentId,
                effectiveName,
                templateName,
                "queued",
                queued.SpawnCapability,
                effectiveModel: null
            );
        }

        // Foreground (blocking) queued spawn: wait for the pump to create+start the agent, then await
        // its completion exactly as an inline foreground spawn would. Honours the caller's ct.
        var startedState = await queued.StateReady.Task.WaitAsync(ct);
        return await AwaitCompletionAsync(startedState, ct);
    }

    /// <summary>
    /// Creates, registers, and starts a sub-agent whose concurrency permit is ALREADY HELD by the
    /// caller (either <see cref="SpawnAsync"/>'s inline fast path or the background queue pump). Sets up
    /// the run task + monitor exactly as an inline spawn does, sends the initial task, and returns the
    /// live <see cref="SubAgentState"/>. On any failure it releases the held permit and rolls back the
    /// partial registration (via <see cref="CleanupFailedSpawnAsync"/> once a state exists), then
    /// rethrows — so neither the inline path nor the pump has to reason about the permit.
    /// </summary>
    private async Task<SubAgentState> StartWithHeldPermitAsync(
        string agentId,
        string effectiveName,
        string templateName,
        SubAgentTemplate template,
        string task,
        string? model,
        string[]? addTools,
        string[]? removeTools,
        int? modelIntelligence,
        string? modelSelectionSource,
        AgentLineage lineage,
        bool runInBackground,
        GateReleaseGuard gateGuard,
        CancellationToken ct,
        FinalReportCompletionGate? reportGate
    )
    {
        SubAgentState? state = null;

        // When this spawn reassigns an already-live name away from a predecessor, remember whom it took
        // it from. If the spawn then fails, cleanup restores the name to that still-live predecessor
        // instead of deleting it - otherwise a failed spawn silently strips a working agent of its name.

        try
        {
            ct.ThrowIfCancellationRequested();
            var (agent, store, ownedProviderAgent, capability, routing) = await CreateSubAgentAsync(
                agentId,
                template,
                model,
                addTools,
                removeTools,
                modelIntelligence,
                modelSelectionSource,
                lineage,
                task,
                effectiveName
            );

            state = new SubAgentState
            {
                AgentId = agentId,
                Lineage = lineage,
                TemplateName = templateName,
                Task = task,
                Agent = agent,
                Template = template,
                ModelOverride = model,
                ModelIntelligence = modelIntelligence,
                AuthoritativeModelSelectionSource = modelSelectionSource,
                EffectiveModelId = routing.EffectiveModelId,
                EffectiveModelIntelligence = routing.EffectiveModelIntelligence,
                ModelSelectionSource = routing.SelectionSource,
                RequestedReasoningEffort = routing.RequestedReasoningEffort,
                ShapedReasoningEffort = routing.ShapedReasoningEffort,
                AddTools = addTools,
                RemoveTools = removeTools,
                SpawnCapability = capability,
                Store = store,
                Name = effectiveName,
                NotifyParentOnCompletion = runInBackground,
                FinalReportGate = reportGate,
            };
            state.SetOwnedProviderAgent(ownedProviderAgent);

            _logger.LogDebug(
                "Resolved sub-agent model routing for {AgentId} named {SpawnName} from template {TemplateName}: "
                    + "requested model {RequestedModel}, requested tier {RequestedModelIntelligence}, "
                    + "template model {TemplateModel}, template tier {TemplateModelIntelligence}, "
                    + "effective model {EffectiveModelId}, effective tier {EffectiveModelIntelligence}, "
                    + "source {RoutingSelectionSource}, requested effort {RequestedReasoningEffort}, "
                    + "shaped effort {ShapedReasoningEffort}",
                agentId,
                effectiveName,
                templateName,
                model,
                modelIntelligence,
                template.DefaultOptions?.ModelId,
                template.ModelIntelligence,
                routing.EffectiveModelId,
                routing.EffectiveModelIntelligence,
                routing.SelectionSource,
                routing.RequestedReasoningEffort,
                routing.ShapedReasoningEffort
            );

            if (TestBeforeAgentRegistrationAsync is { } beforeRegistration)
            {
                await beforeRegistration();
            }

            ct.ThrowIfCancellationRequested();

            // Registration is the commit point for a constructed agent. Serialize it with the same
            // shutdown gate used by queue admission: if disposal started while provider construction was
            // awaiting, fail here so cleanup disposes the uncommitted agent instead of registering it after
            // DisposeAsync already enumerated the registry.
            lock (_spawnQueue)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0 || _quiesced, this);
                _agents[agentId] = state;
                if (!string.IsNullOrWhiteSpace(effectiveName))
                {
                    // First writer wins, and the winner was decided at admission time. This used to
                    // reassign the name to the newcomer and log a warning nobody reads, so a caller
                    // mid-conversation with the first agent silently started addressing the second.
                    // The write cannot steal: with collaboration off the name was already claimed
                    // atomically for this agent by GrantLegacyName, and with it on the directory
                    // guarantees the granted name is unique across the hierarchy.
                    _namesToIds[effectiveName] = agentId;
                }
            }

            // Start the agent loop in the background
            ConfigureRunAdmission(state, gateGuard);
            if (agent is MultiTurnAgentLoop { SubAgentManager: { } childManager })
            {
                childManager.FinalReportGate = reportGate;
            }
            SyncCollaborationStatus(agentId, AgentCollaborationStatuses.Running);
            var cts = state.Cts;
            state.RunTask = RunUnderActorScopeAsync(agent, agentId, effectiveName, cts.Token);

            // Start monitoring BEFORE sending the task to avoid subscribe-after-send race:
            // if SendAsync triggers a fast completion before the monitor subscribes,
            // the RunCompletedMessage would fire with no subscriber listening.
            state.MonitorTask = MonitorSubAgentAsync(state, gateGuard, state.CurrentRunGeneration, cts.Token);

            // Send the task as user input (triggers first turn)
            _ = await agent.SendAsync([new TextMessage { Role = Role.User, Text = task }], ct: ct);

            _logger.LogInformation(
                "Spawned sub-agent {AgentId} from template {Template} (background={Background}) with task length {TaskLength}",
                agentId,
                templateName,
                runInBackground,
                task?.Length ?? 0
            );

            return state;
        }
        catch
        {
            if (state == null)
            {
                // Failed before a SubAgentState existed (e.g. CreateSubAgent threw): the
                // monitor never started, so this guard is the only path that will ever
                // release the slot. Collaboration admission happened earlier still, so the
                // root-wide lease has to be handed back here too - nothing downstream knows
                // about an agent that was never constructed, and a lease left behind would
                // shrink the whole hierarchy's capacity permanently.
                gateGuard.ReleaseOnce(_concurrencyGate);
                WithdrawAgent(agentId);

                // Admission claimed the name too, for the same reason it took the lease: both are
                // root-wide reservations made before anything downstream knows this agent exists. A
                // name left claimed here would suffix every later spawn that asks for it.
                ReleaseNameClaim(effectiveName, agentId);
            }
            else
            {
                // State may have been constructed but rejected at the shutdown-serialized registration
                // boundary, or it may have registered and failed later. The shared cleanup handles both:
                // dictionary removals are idempotent and it disposes the constructed loop/provider.
                await CleanupFailedSpawnAsync(agentId, effectiveName, state, gateGuard);
            }

            throw;
        }
    }

    /// <summary>
    /// Background pump for defer-queued spawns: when <see cref="SpawnAsync"/> finds the pool full it
    /// enqueues the spawn instead of throwing, and this loop starts each queued spawn FIFO as a permit
    /// frees. It runs for the manager's lifetime (cancelled at disposal) and acquires permits with its
    /// OWN lifetime token — NOT any caller's — so a queued BACKGROUND spawn outlives the parent turn
    /// that requested it. A queued FOREGROUND (blocking) caller is bridged its live state via
    /// <see cref="QueuedSpawn.StateReady"/>. The pump holds no permit while parked, so it can never
    /// deadlock a permit-holder.
    /// </summary>
    /// <summary>
    ///     Runs a sub-agent's loop with <see cref="AgentActorScope" /> set to that agent, so tools this
    ///     child shares with the rest of the conversation can tell who is calling them.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The conversation's todo board is the reason this exists (bug 19): one
    ///         <c>TaskManager</c> instance serves the root and every sub-agent, its tool methods are the
    ///         model-facing surface and cannot carry a caller argument, and a sub-agent's
    ///         <c>bulk-initialize(clearExisting: true)</c> wiped the root's board. The scope is what lets
    ///         the board refuse that clear without refusing the root's.
    ///     </para>
    ///     <para>
    ///         A dedicated <c>async</c> method rather than a <c>using</c> around the bare
    ///         <c>RunAsync</c> call: both read the same on the page, but only this one keeps the scope
    ///         open for the run's whole lifetime instead of relying on the execution context captured at
    ///         the loop's first await. The scope covers the run loop, which is where every tool call for
    ///         this agent is dispatched from — <c>SendAsync</c> only enqueues.
    ///     </para>
    /// </remarks>
    private static async Task RunUnderActorScopeAsync(
        IMultiTurnAgent agent,
        string agentId,
        string? displayName,
        CancellationToken ct
    )
    {
        using var scope = AgentActorScope.Begin(agentId, displayName);
        await agent.RunAsync(ct);
    }

    private async Task RunSpawnPumpAsync(CancellationToken pumpCt)
    {
        while (!pumpCt.IsCancellationRequested)
        {
            try
            {
                await _queueSignal.WaitAsync(pumpCt);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_spawnQueue.TryDequeue(out var queued))
            {
                // Spurious wake or drained by disposal; loop and re-check cancellation.
                continue;
            }

            if (queued.CallerCancellation.IsCancellationRequested)
            {
                CancelQueuedSpawn(queued, queued.CallerCancellation);
                continue;
            }

            using var waitCts = queued.RunInBackground
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(pumpCt, queued.CallerCancellation);
            try
            {
                await _concurrencyGate.WaitAsync(waitCts?.Token ?? pumpCt);
            }
            catch (OperationCanceledException)
                when (queued.CallerCancellation.IsCancellationRequested && !pumpCt.IsCancellationRequested)
            {
                CancelQueuedSpawn(queued, queued.CallerCancellation);
                continue;
            }
            catch (OperationCanceledException)
            {
                // Manager disposing before a permit was available: fault the waiter so a foreground
                // caller unblocks (with cancellation) instead of hanging, then stop pumping.
                CancelQueuedSpawn(queued, pumpCt);
                break;
            }

            if (queued.CallerCancellation.IsCancellationRequested)
            {
                _ = _concurrencyGate.Release();
                CancelQueuedSpawn(queued, queued.CallerCancellation);
                continue;
            }

            // Reservation bridges removal from the queue registry through registration of the
            // live state, including an asynchronous provider construction.
            IDisposable? reportReservation;
            try
            {
                reportReservation = queued.FinalReportGate?.ReserveWork();
            }
            catch
            {
                _ = _concurrencyGate.Release();
                CancelQueuedSpawn(queued, queued.CallerCancellation);
                continue;
            }

            using (reportReservation)
            {
                lock (_spawnQueue)
                {
                    RemoveQueuedSpawn(queued);
                    _spawnsStarting++;
                }

                var gateGuard = new GateReleaseGuard();
                try
                {
                    var state = await StartWithHeldPermitAsync(
                        queued.AgentId,
                        queued.EffectiveName,
                        queued.TemplateName,
                        queued.Template,
                        queued.Task,
                        queued.Model,
                        queued.AddTools,
                        queued.RemoveTools,
                        queued.ModelIntelligence,
                        queued.ModelSelectionSource,
                        queued.Lineage,
                        queued.RunInBackground,
                        gateGuard,
                        queued.RunInBackground ? pumpCt : queued.CallerCancellation,
                        queued.FinalReportGate
                    );

                    if (queued.RunInBackground)
                    {
                        // Nobody awaits a background queued spawn's completion; observe faults so a
                        // faulted run never surfaces as an UnobservedTaskException.
                        ObserveCompletionFaults(state);
                    }

                    // Unblocks a foreground caller (no-op for background, whose StateReady fault was already
                    // observed at enqueue).
                    _ = queued.StateReady.TrySetResult(state);
                }
                catch (Exception ex)
                {
                    // StartWithHeldPermitAsync already released the permit + rolled back registration.
                    _logger.LogError(
                        ex,
                        "Queued sub-agent {AgentId} (template {Template}) failed to start after dequeue.",
                        queued.AgentId,
                        queued.TemplateName
                    );
                    queued.FinalReportGate?.Fail();
                    _ = queued.StateReady.TrySetException(ex);
                }
                finally
                {
                    lock (_spawnQueue)
                    {
                        _spawnsStarting--;
                    }
                }
            }
        }

        // Fault any spawns still queued at shutdown so a foreground caller blocked on StateReady does
        // not hang past disposal. Routed through CancelQueuedSpawn (not a bare RemoveQueuedSpawn +
        // TrySetCanceled) so this exit also hands back the root-wide capacity lease and retires the
        // directory row admission took at queue time - the same accounting every other pre-start exit
        // in this loop already gets. RetireAgent is idempotent, so this is safe even though
        // DisposeAsync's own admissions sweep (see the loop over _admissions.Keys near the end of
        // DisposeAsync) would otherwise catch anything left behind here.
        while (_spawnQueue.TryDequeue(out var pending))
        {
            CancelQueuedSpawn(pending, CancellationToken.None);
        }
    }

    private void RemoveQueuedSpawn(QueuedSpawn queued)
    {
        _ = _queuedSpawns.TryRemove(queued.AgentId, out _);
        if (_queuedNamesToIds.TryGetValue(queued.EffectiveName, out var mapped) && mapped == queued.AgentId)
        {
            _ = _queuedNamesToIds.TryRemove(queued.EffectiveName, out _);
        }
    }

    /// <summary>
    /// Abandons a queued spawn that never got its held permit: drops the local queue bookkeeping,
    /// hands back the collaboration admission the queue-time <see cref="AdmitAgent"/> call
    /// already granted, and unblocks a foreground caller waiting on <see cref="QueuedSpawn.StateReady"/>.
    /// </summary>
    /// <remarks>
    /// Every pre-start cancellation exit in <see cref="RunSpawnPumpAsync"/> must go through here rather
    /// than calling <see cref="RemoveQueuedSpawn"/> directly: admission reserves a root-wide capacity
    /// lease and a "queued" directory entry BEFORE the spawn ever reaches this queue, so a cancellation
    /// that only clears the queue leaves both behind. Left behind, they never come back — the lease
    /// stays charged against <c>MaxTotalAgents</c> and the directory entry stays "queued" forever — so
    /// repeated cancelled queued spawns permanently shrink the collaboration's capacity. No-op when
    /// collaboration is off, or when the admission was already retired (idempotent, like
    /// <see cref="RetireAgent"/> itself).
    /// </remarks>
    private void CancelQueuedSpawn(QueuedSpawn queued, CancellationToken cancellationToken)
    {
        // Cancellation can race final-report inspection. The queued entry must remain
        // represented by either this reservation or the queue until it is fully retired.
        IDisposable? reservation = null;
        try
        {
            reservation = queued.FinalReportGate?.ReserveWork();
        }
        catch (InvalidOperationException)
        {
            // Admission was already closed or failed; still retire the queued entry.
            queued.FinalReportGate?.Fail();
        }

        using (reservation)
        {
            RemoveQueuedSpawn(queued);
            RetireAgent(queued.AgentId, AgentCollaborationStatuses.Stopped);
            queued.FinalReportGate?.Fail();
            _ = queued.StateReady.TrySetCanceled(cancellationToken);
        }
    }

    /// <summary>
    /// Serializes the JSON spawn receipt returned to the calling tool. <paramref name="status"/> is
    /// <c>"spawned"</c> for a spawn that started immediately or <c>"queued"</c> for one deferred to the
    /// pump because the pool was full.
    /// </summary>
    /// <remarks>
    /// #671: identity and status alone cannot tell a dispatcher whether the delegate can do the work,
    /// so the receipt also carries the delegate's effective tools, whether it may sub-delegate, the
    /// live capacity its next spawn competes for, and any capability the spawn asked for and did not
    /// get. <c>model</c> is the model the delegate actually runs on, so a caller that named another id
    /// (dropped as unknown, or beaten by a resolved tier) cannot report the one it asked for; it is
    /// omitted for a queued spawn, whose model is not resolved until the pump starts it. Mismatch fields are OMITTED when there is nothing to report, so an ordinary receipt stays
    /// small and a present field always means something happened. Delegation and capacity are omitted
    /// rather than invented when the manager runs without a collaboration, where neither exists.
    /// </remarks>
    private string SerializeSpawnReceipt(
        string agentId,
        string name,
        string templateName,
        string status,
        SpawnCapabilityRecord capability,
        string? effectiveModel
    )
    {
        var child = GetChildCollaboration(agentId);
        var receipt = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["agent_id"] = agentId,
            ["name"] = name,
            ["template"] = templateName,
            ["status"] = status,
            ["tools"] = capability.Tools,
            ["tools_source"] = capability.ToolsSource,
            // Always present: "may I hand this delegate work that needs its own delegates?" is the
            // question a dispatcher asks on every spawn, and a missing answer reads as "maybe".
            ["can_delegate"] = child?.CanDelegate ?? false,
        };

        if (!string.IsNullOrWhiteSpace(effectiveModel))
        {
            receipt["model"] = effectiveModel;
        }

        if (child is not null && Collaboration is { } parent)
        {
            receipt["delegation_depth"] = child.Context.DelegationDepth;
            receipt["remaining_delegation_depth"] = Math.Max(
                0,
                child.Options.MaxDelegationDepth - child.Context.DelegationDepth
            );
            receipt["capacity"] = new
            {
                // A permit is held for the whole run, so the semaphore's free count IS the live
                // in-flight number - including this spawn, which already holds one.
                running = _options.MaxConcurrentSubAgents - _concurrencyGate.CurrentCount,
                max_concurrent = _options.MaxConcurrentSubAgents,
                total = parent.Directory.Capacity.InUse,
                max_total = parent.Directory.Capacity.Capacity,
            };
        }

        AddWhenAny(receipt, SpawnCapabilityCodes.UnmatchedAddTools, capability.UnmatchedAddTools);
        AddWhenAny(receipt, SpawnCapabilityCodes.UnremovableTools, capability.UnremovableTools);
        AddWhenAny(receipt, SpawnCapabilityCodes.RemoveToolsWithheldNothing, capability.RemoveToolsWithheldNothing);
        AddWhenAny(receipt, SpawnCapabilityCodes.RemoveToolsRestoredByPolicy, capability.RestoredByRequiredTools);

        if (capability.EmptyInheritedToolset)
        {
            receipt[SpawnCapabilityCodes.EmptyInheritedToolset] = true;
        }

        if (capability.UnknownModel is { } unknownModel)
        {
            receipt[SpawnCapabilityCodes.UnknownModel] = unknownModel;
        }

        if (capability.NextAction is { } nextAction)
        {
            receipt["next_action"] = nextAction;
        }

        return JsonSerializer.Serialize(receipt);

        static void AddWhenAny(Dictionary<string, object?> target, string code, IReadOnlyList<string> values)
        {
            if (values.Count > 0)
            {
                target[code] = values;
            }
        }
    }

    /// <summary>
    /// Attaches a fault-only observer to a task nobody will await, so a fault it may carry never
    /// surfaces as an <c>UnobservedTaskException</c> during GC. (Cancelled/completed tasks are safe to
    /// leave unobserved; only faults matter.)
    /// </summary>
    private static void ObserveTaskFault(Task task)
    {
        _ = task.ContinueWith(
            static t =>
            {
                _ = t.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <summary>
    /// Resolves a caller-requested <paramref name="requested"/> subagent_type onto a registered
    /// template key, tolerating the common mismatch where an authored workflow or a parent LLM omits
    /// or misstates the <c>plugin:</c> prefix (e.g. asks for <c>logging-review</c> or
    /// <c>code-reviewer:logging-review</c> when the registered key is <c>debugging:logging-review</c>).
    /// Without this, an exact-match miss threw "Unknown template", and controller LLMs then silently
    /// collapsed to <c>general-purpose</c> — the specialised agent the workflow asked for never ran.
    /// </summary>
    /// <remarks>
    /// Resolution order, most-specific first (exact always wins, so fully-qualified names and the
    /// built-ins are never re-routed):
    /// <list type="number">
    ///   <item>Exact (ordinal) key match.</item>
    ///   <item>Case-insensitive exact key match.</item>
    ///   <item>Skill-segment match: the segment after the LAST <c>':'</c> of the request compared
    ///   case-insensitively against each key's own last-<c>':'</c> segment. A UNIQUE match
    ///   auto-resolves; SEVERAL matches are returned as <paramref name="suggestions"/> so the caller
    ///   can re-issue with an exact name (an LLM decides which; a deterministic caller sees the list).</item>
    /// </list>
    /// </remarks>
    /// <param name="requested">The requested subagent_type (may be bare or mis-prefixed).</param>
    /// <param name="templates">The live template snapshot to resolve against.</param>
    /// <param name="resolved">The registered key to spawn, when resolution succeeds.</param>
    /// <param name="suggestions">
    /// Candidate keys when the request is ambiguous (several agents share its skill segment); empty
    /// when the request is simply unknown. Only meaningful when the method returns false.
    /// </param>
    /// <returns>True when <paramref name="requested"/> resolves to exactly one template.</returns>
    internal static bool TryResolveTemplateName(
        string requested,
        IReadOnlyDictionary<string, SubAgentTemplate> templates,
        out string resolved,
        out IReadOnlyList<string> suggestions
    )
    {
        ArgumentNullException.ThrowIfNull(templates);
        resolved = string.Empty;
        suggestions = [];

        if (string.IsNullOrWhiteSpace(requested))
        {
            return false;
        }

        // 1. Exact ordinal match — the fast, unchanged path for correct names.
        if (templates.ContainsKey(requested))
        {
            resolved = requested;
            return true;
        }

        // 2. Case-insensitive exact match.
        foreach (var key in templates.Keys)
        {
            if (string.Equals(key, requested, StringComparison.OrdinalIgnoreCase))
            {
                resolved = key;
                return true;
            }
        }

        // 3. Skill-segment match (the plugin-prefix-insensitive case). Compare the part after the
        //    last ':' on both sides so 'logging-review' and 'code-reviewer:logging-review' both
        //    match the registered 'debugging:logging-review'.
        var requestedSegment = LastSegment(requested);
        var segmentMatches = new List<string>();
        foreach (var key in templates.Keys)
        {
            if (string.Equals(LastSegment(key), requestedSegment, StringComparison.OrdinalIgnoreCase))
            {
                segmentMatches.Add(key);
            }
        }

        if (segmentMatches.Count == 1)
        {
            resolved = segmentMatches[0];
            return true;
        }

        if (segmentMatches.Count > 1)
        {
            // Ambiguous: hand the candidates back so the caller can re-issue with an exact name.
            // Sort ordinally so the suggestion order (and the message built from it) is deterministic:
            // the live snapshot is an ImmutableDictionary whose key iteration order follows per-process
            // randomized string hashing, so an unsorted list would vary run-to-run.
            segmentMatches.Sort(StringComparer.Ordinal);
            suggestions = segmentMatches;
        }

        return false;
    }

    /// <summary>The segment after the last <c>':'</c> in <paramref name="key"/> (the whole string when none).</summary>
    private static string LastSegment(string key)
    {
        var idx = key.LastIndexOf(':');
        return idx >= 0 && idx < key.Length - 1 ? key[(idx + 1)..] : key;
    }

    /// <summary>
    /// Builds a short, human-readable handle for a sub-agent whose caller did not supply a
    /// <c>name</c>. Uses the resolved template's last <c>':'</c> segment (dropping any plugin prefix,
    /// e.g. <c>code-reviewer:performance-review</c> -&gt; <c>performance-review</c>) plus the agent's
    /// ordinal (#705), so the agent surfaces in telemetry and is addressable by SendMessage as e.g.
    /// <c>performance-review-3</c> — the same number its id carries.
    /// </summary>
    private static string DeriveReadableName(string templateName, int ordinal)
    {
        var role = LastSegment(templateName);
        if (string.IsNullOrWhiteSpace(role))
        {
            role = "agent";
        }

        return $"{role}-{ordinal}";
    }

    /// <summary>
    /// The name a spawn will answer to when there is no collaboration directory to arbitrate: the one
    /// it asked for, or that name suffixed with its ordinal when a live agent already holds it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately the same rule as <c>AgentCollaborationDirectory</c>'s. These two paths used to
    /// disagree outright — the directory latched a collided name permanently unusable, this map handed
    /// it to the newcomer — and which policy applied depended only on whether collaboration happened to
    /// be switched on. One bricked a name, the other misrouted messages to the wrong agent.
    /// </para>
    /// <para>
    /// A FINISHED sub-agent still holds its name, matching the directory's treatment of a retired one.
    /// That is not an oversight: a completed sub-agent stays in <see cref="_agents"/> precisely so it
    /// can be sent a follow-up, so handing its name to a newcomer would route that follow-up to a
    /// different agent — the exact defect this method exists to prevent. Only an agent removed
    /// outright, by <see cref="CleanupFailedSpawnAsync"/> after a failed spawn, frees its name.
    /// </para>
    /// </remarks>
    private string GrantLegacyName(string name, string agentId)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        // Same rule as the directory's GrantAndBindName: a name shaped like a canonical id is taken by
        // the agent that id will denote, because TryResolveAgentId consults ids before names and would
        // hand the name to that newcomer the moment it was minted.
        var shapedLikeAnId =
            SubAgentThreadIds.IsOrdinalAgentId(name) && !string.Equals(name, agentId, StringComparison.Ordinal);

        if (!shapedLikeAnId && _namesToIds.TryAdd(name, agentId))
        {
            return name;
        }

        // No same-id branch, unlike the directory's equivalent: this runs once per spawn and the
        // ordinal allocator mints a fresh id each time, so a name already claimed here is always
        // another agent's.
        var suffix = SubAgentThreadIds.IsOrdinalAgentId(agentId)
            ? agentId[SubAgentThreadIds.AgentIdPrefix.Length..]
            : agentId;

        var candidate = $"{name}-{suffix}";
        var attempt = 0;

        // Terminates because every iteration proposes a candidate it has not proposed before.
        while (!_namesToIds.TryAdd(candidate, agentId))
        {
            candidate = $"{name}-{suffix}-{++attempt}";
        }

        return candidate;
    }

    /// <summary>
    /// Gives back a name claimed at admission time by a spawn that then failed, so a name is not
    /// reserved forever by an agent that never existed. A no-op unless the name still maps to this
    /// agent — a later spawn may legitimately hold it by now.
    /// </summary>
    private void ReleaseNameClaim(string? name, string agentId)
    {
        if (!string.IsNullOrWhiteSpace(name) && _namesToIds.TryGetValue(name, out var mapped) && mapped == agentId)
        {
            _ = _namesToIds.TryRemove(name, out _);
        }
    }

    /// <summary>
    /// Rolls back a spawn that failed after its <see cref="SubAgentState"/> was registered
    /// (possibly after the monitor already started, e.g. because <c>agent.SendAsync</c> threw):
    /// removes the partial registration from <see cref="_agents"/>/<see cref="_namesToIds"/>,
    /// cancels the sub-agent's <see cref="SubAgentState.Cts"/>, and awaits its
    /// <see cref="SubAgentState.RunTask"/>/<see cref="SubAgentState.MonitorTask"/> (if started)
    /// so neither leaks as an orphaned, unobserved background task. The concurrency slot itself
    /// is released via <paramref name="gateGuard"/> - the same, per-epoch
    /// <see cref="GateReleaseGuard"/> instance the (possibly already-started) monitor holds - so
    /// this is a no-op if the monitor's own completion/finally path already released it first.
    /// </summary>
    private async Task CleanupFailedSpawnAsync(
        string agentId,
        string? name,
        SubAgentState state,
        GateReleaseGuard gateGuard
    )
    {
        _ = _agents.TryRemove(agentId, out _);
        // Withdrawn rather than retired: this cleanup runs only from the spawn path, for an agent whose
        // first turn was never sent, so nothing has been said about it that a retained entry would explain.
        WithdrawAgent(agentId);

        // The guard on the mapped id is what makes the removal safe. A spawn can no longer take a name
        // from a live predecessor — it is granted a suffixed one instead — so a name this spawn owns is
        // a name only it ever owned, and there is nothing to restore to anybody else.
        if (!string.IsNullOrWhiteSpace(name) && _namesToIds.TryGetValue(name, out var mappedId) && mappedId == agentId)
        {
            _ = _namesToIds.TryRemove(name, out _);
        }

        try
        {
            await state.Cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down by a racing path; nothing to cancel.
        }

        // Bounded (#396 review pass): this cleanup runs whenever a spawn fails after RunTask and/or
        // MonitorTask already started -- including a background QUEUED spawn's SendAsync failing
        // because DisposeAsync just cancelled the pump's own token (the pump's cancellation races
        // ahead of this per-agent Cts.CancelAsync() above). If the failed spawn's RunTask ignores its
        // own token, an unbounded await here never returns -- which hangs whichever caller is awaiting
        // this cleanup. On the dispose race that caller is, transitively, the pump loop, and behind
        // that DisposeAsync's own (now-bounded) await of the pump -- so leaving THESE awaits unbounded
        // would still let a single wedged spawn hang shutdown, just one hop further away. The same
        // bound applies unconditionally, including outside any dispose race: a spawn cleanup that
        // never returns during ordinary operation would starve the FIFO pump just as badly.
        if (state.RunTask != null)
        {
            await AwaitBoundedTaskAsync(state.RunTask, $"RunTask for sub-agent {agentId}", "spawn cleanup");
        }

        if (state.MonitorTask != null)
        {
            await AwaitBoundedTaskAsync(state.MonitorTask, $"MonitorTask for sub-agent {agentId}", "spawn cleanup");
        }

        try
        {
            await state.Agent.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent dispose failed during spawn cleanup for sub-agent {AgentId}", agentId);
        }

        try
        {
            await state.DisposeOwnedProviderAgentAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider dispose failed during spawn cleanup for sub-agent {AgentId}", agentId);
        }

        state.Cts.Dispose();
        if (state.Store is IAsyncDisposable disposableStore)
        {
            try
            {
                await disposableStore.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Store dispose failed during spawn cleanup for sub-agent {AgentId}", agentId);
            }
        }

        gateGuard.ReleaseOnce(_concurrencyGate);
    }

    /// <summary>
    /// Continue an existing sub-agent identified by its id or caller-supplied name.
    /// A running agent receives the message in its current run; a finished agent is
    /// restarted. When <paramref name="runInBackground"/> is false (default), blocks
    /// until the (re)started run completes and returns its final answer; when true,
    /// returns a JSON receipt immediately and relays the result to the parent.
    /// </summary>
    public async Task<string> SendMessageAsync(
        string target,
        string prompt,
        bool runInBackground = false,
        CancellationToken ct = default
    )
    {
        return await SendMessageAsync(target, new TextMessage { Role = Role.User, Text = prompt }, runInBackground, ct);
    }

    /// <summary>
    /// Continues a sub-agent with an already-formed message rather than plain text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The collaboration delivery path uses this so an <see cref="AgentMessage"/> reaches the target as
    /// itself. Flattening it to text would strip the structured sender, type, and correlation that the
    /// UI and the persisted history read, leaving only the rendered envelope — and a rehydrated
    /// conversation would then have no way to tell an agent-to-agent message from anything else a user
    /// might have typed.
    /// </para>
    /// <para>
    /// Public because a host's out-of-band notifications (a todo-board nudge or digest, #690) must take
    /// THIS path too: a child whose run finished normally retains its loop and owned provider for warm
    /// follow-ups. This method coordinates lifecycle and admission, rebuilding only when the existing
    /// runtime is unusable (or refusing observably). <see cref="TryGetAgent"/> alone does not establish
    /// whether the child can accept another run.
    /// </para>
    /// </remarks>
    public async Task<string> SendMessageAsync(
        string target,
        IMessage message,
        bool runInBackground,
        CancellationToken ct
    )
    {
        var reportGate = FinalReportGate;
        using var reservation = reportGate?.ReserveWork();
        try
        {
            return await SendMessageCoreAsync(target, message, runInBackground, ct, reportGate);
        }
        catch (Exception ex)
        {
            if (ex is not ArgumentException and not SubAgentNotStartedException)
            {
                reportGate?.Fail();
            }

            throw;
        }
    }

    private async Task<string> SendMessageCoreAsync(
        string target,
        IMessage message,
        bool runInBackground,
        CancellationToken ct,
        FinalReportCompletionGate? reportGate
    )
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_spawnQueue)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0 || _quiesced, this);
            _messagesInFlight++;
        }

        try
        {
            return await ContinueAgentAsync(target, message, runInBackground, ct, reportGate);
        }
        finally
        {
            lock (_spawnQueue)
            {
                _messagesInFlight--;
            }
        }
    }

    private async Task<string> ContinueAgentAsync(
        string target,
        IMessage message,
        bool runInBackground,
        CancellationToken ct,
        FinalReportCompletionGate? reportGate
    )
    {
        var messageLength = (message as ICanGetText)?.GetText()?.Length ?? 0;
        var agentId = ResolveAgentId(target);
        if (_queuedSpawns.TryGetValue(agentId, out _))
        {
            // Typed rather than a bare InvalidOperationException so a tool handler can turn this one
            // recoverable condition into a coded result for the model without matching on the message.
            throw new SubAgentNotStartedException(target, agentId);
        }

        var state = _agents[agentId];
        state.FinalReportGate = reportGate;
        if (state.Agent is MultiTurnAgentLoop { SubAgentManager: { } childManager })
        {
            childManager.FinalReportGate = reportGate;
        }

        // Decide how to continue this sub-agent atomically against a concurrent terminal completion and
        // any other concurrent continuation. An admitted "inject into the running loop" holds a send
        // lease that a terminal owned-provider disposal awaits, so a send can never race the provider
        // being disposed; a finished run is restarted with a fresh provider by exactly ONE caller (any
        // others await that restart and then inject into the re-armed loop). See
        // SubAgentState.BeginContinuation.
        bool wasRunning;
        while (true)
        {
            var decision = state.BeginContinuation(runInBackground);

            if (decision.Mode == ContinuationMode.Inject)
            {
                // A finished completion is replaced so this run can be awaited fresh; a pending one
                // (running agent) is kept so existing waiters observe the next resolution.
                state.ResetCompletionIfFinished();

                // The caller owns BeginContinuation/EndInjectLease; the helper performs the send under
                // that already-held lease and reports whether the run's lifecycle cancelled it.
                bool injectCancelledByLifecycle;
                List<IMessage> injected = [message];
                try
                {
                    injectCancelledByLifecycle = await InjectIntoRunningLoopAsync(state, injected, ct);
                }
                finally
                {
                    state.EndInjectLease();
                }

                if (injectCancelledByLifecycle)
                {
                    // The lease is released; re-enter the decision loop. The run is now terminal, so
                    // BeginContinuation routes this to a fresh-provider restart that delivers the prompt.
                    continue;
                }

                _logger.LogInformation(
                    "Sent message to running sub-agent {AgentId} ({MessageLength} chars)",
                    agentId,
                    messageLength
                );

                wasRunning = true;
                break;
            }

            if (decision.Mode == ContinuationMode.Restart)
            {
                state.ResetCompletionIfFinished();

                try
                {
                    await RestartRunAsync(state, message, ct);
                }
                finally
                {
                    state.EndRestart();
                }

                wasRunning = false;
                break;
            }

            // AwaitRestart: another caller owns the in-flight restart. Wait for it to finish, then
            // re-evaluate — the restart flips the loop back to Running, so the retry injects into it.
            await decision.RestartCompleted!.WaitAsync(ct);
        }

        if (runInBackground)
        {
            ObserveCompletionFaults(state);

            return JsonSerializer.Serialize(
                new
                {
                    agent_id = agentId,
                    name = state.Name,
                    status = wasRunning ? "message_sent" : "resumed",
                }
            );
        }

        return await AwaitCompletionAsync(state, ct);
    }

    /// <summary>
    /// Attempts to deliver out-of-band context (a sandbox-discovered directory <c>CLAUDE.md</c>/
    /// <c>AGENTS.md</c>) into a currently-running sub-agent identified by its scoped transcript thread id.
    /// Implements the running-branch half of <see cref="ISubAgentContextSink"/>: it delivers ONLY into a
    /// genuinely-running loop under a side-effect-free inject lease, and NEVER restarts a finished run,
    /// mutates the parent-relay preference, or relays a spurious completion. A target that is not safely
    /// running is refused so the caller drops the delivery (it must not fall back to the primary).
    /// </summary>
    /// <returns>
    /// <see cref="SubAgentContextDeliveryResult.NotOwned"/> when no live sub-agent matches
    /// <paramref name="agentId"/>; <see cref="SubAgentContextDeliveryResult.Delivered"/> when injected into
    /// a running loop; <see cref="SubAgentContextDeliveryResult.TargetNotDeliverable"/> when the matched
    /// sub-agent is finished/terminating (dropped, never restarted).
    /// </returns>
    public async Task<SubAgentContextDeliveryResult> TryDeliverToRunningAsync(
        string agentId,
        IReadOnlyList<IMessage> messages,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(messages);

        if (
            !SubAgentThreadIds.TryGetAgentId(agentId, out var resolvedId)
            || !_agents.TryGetValue(resolvedId, out var state)
            || !string.Equals(state.Agent.ThreadId, agentId, StringComparison.Ordinal)
        )
        {
            // Ordinal ids and names are not unique across roots sharing a sandbox session.
            return SubAgentContextDeliveryResult.NotOwned;
        }

        // Admit ONLY under a side-effect-free inject lease — NOT BeginContinuation, which would clobber the
        // relay preference and claim the restart. A finished/terminating target refuses the lease: the
        // context is dropped, never restarted, never relayed, never run through a disposing provider.
        if (!state.TryBeginInjectLease())
        {
            return SubAgentContextDeliveryResult.TargetNotDeliverable;
        }

        try
        {
            if (state.Agent is not IContextNotificationSink sink)
            {
                return SubAgentContextDeliveryResult.TargetNotDeliverable;
            }
            using var linkedCts = state.LinkLifecycleToken(ct);
            foreach (var message in messages)
            {
                if (message is not NotifyMessage notify || !await sink.TryAppendContextAsync(notify, linkedCts.Token))
                {
                    return SubAgentContextDeliveryResult.TargetNotDeliverable;
                }
            }
            return SubAgentContextDeliveryResult.Delivered;
        }
        finally
        {
            state.EndInjectLease();
        }
    }

    /// <summary>
    /// Performs an inject send into the sub-agent's currently-running loop under a send lease the CALLER
    /// already holds (via <see cref="SubAgentState.BeginContinuation"/> or
    /// <see cref="SubAgentState.TryBeginInjectLease"/>) and releases (via
    /// <see cref="SubAgentState.EndInjectLease"/>). Links the caller token with the run's lifecycle token
    /// so a terminal owned-provider disposal can unblock a wedged send. Carries NEITHER a
    /// <see cref="SubAgentState.NotifyParentOnCompletion"/> mutation NOR
    /// <see cref="SubAgentState.ResetCompletionIfFinished"/> — those are the caller's concern.
    /// </summary>
    /// <returns><c>true</c> when the send was cancelled specifically by the run's LIFECYCLE token (terminal
    /// disposal began) so the loop is finishing — the caller re-evaluates (SendMessage restart) or drops
    /// (context delivery); <c>false</c> when the send landed.</returns>
    private static async Task<bool> InjectIntoRunningLoopAsync(
        SubAgentState state,
        IReadOnlyList<IMessage> messages,
        CancellationToken ct
    )
    {
        using var linkedCts = state.LinkLifecycleToken(ct);
        var payload = messages as List<IMessage> ?? [.. messages];
        try
        {
            _ = await state.Agent.SendAsync(payload, ct: linkedCts.Token);
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && linkedCts.IsCancellationRequested)
        {
            // Cancelled specifically by the run's LIFECYCLE token (terminal disposal began) — NOT by the
            // caller, and NOT an internal SendAsync cancellation unrelated to either supplied token (which
            // must propagate rather than be swallowed, to avoid duplicate delivery / an unbounded retry).
            return true;
        }
    }

    /// <summary>
    /// Resolves a caller-supplied target (agent id or name) to a concrete agent id.
    /// </summary>
    private string ResolveAgentId(string target)
    {
        if (TryResolveAgentId(target, out var agentId))
        {
            return agentId;
        }

        throw new ArgumentException($"Unknown sub-agent '{target}'. Provide a valid agent id or name.", nameof(target));
    }

    /// <summary>
    /// Non-throwing counterpart to <see cref="ResolveAgentId"/>: resolves a target (agent id or name) to a
    /// concrete, still-registered agent id. Returns false (rather than throwing) when the target matches no
    /// live sub-agent, so a caller can distinguish "not ours" from a deliverable target without exceptions.
    /// </summary>
    private bool TryResolveAgentId(string target, out string agentId)
    {
        if (Collaboration is { } collaboration)
        {
            // Use the same identity and ambiguity rules as messaging, without widening ownership.
            var resolved = collaboration.Directory.Resolve(target).Entry;
            if (
                resolved is not null
                && (_agents.ContainsKey(resolved.AgentId) || _queuedSpawns.ContainsKey(resolved.AgentId))
            )
            {
                agentId = resolved.AgentId;
                return true;
            }

            agentId = string.Empty;
            return false;
        }

        if (_agents.ContainsKey(target) || _queuedSpawns.ContainsKey(target))
        {
            agentId = target;
            return true;
        }

        if (_namesToIds.TryGetValue(target, out var id) && _agents.ContainsKey(id))
        {
            agentId = id;
            return true;
        }

        if (_queuedNamesToIds.TryGetValue(target, out id) && _queuedSpawns.ContainsKey(id))
        {
            agentId = id;
            return true;
        }

        agentId = string.Empty;
        return false;
    }

    /// <summary>
    /// Restarts a finished (completed/error/stopped) sub-agent's run with a new message, or with none to
    /// only rebuild its loop from its transcript (<see cref="TryResolveToolCallAsync"/>).
    /// On success the new monitor owns the concurrency gate; on failure the gate is released.
    /// </summary>
    private async Task RestartRunAsync(SubAgentState state, IMessage? message, CancellationToken ct)
    {
        if (!await _concurrencyGate.WaitAsync(TimeSpan.FromSeconds(5), ct))
        {
            throw new InvalidOperationException(
                $"Max concurrent sub-agents ({_options.MaxConcurrentSubAgents}) "
                    + $"reached. Cannot resume agent '{state.AgentId}'."
            );
        }

        // One independent release-guard instance for this gate-acquisition epoch (see
        // GateReleaseGuard): the previous epoch (the original spawn or an earlier restart)
        // already released its own slot via its OWN guard instance when that run finished (or
        // will do so once its still-in-flight monitor task, awaited below, actually exits) - a
        // fresh instance here, rather than resetting a shared flag in place, means this new
        // epoch's release can never be conflated with (or spuriously consumed by) that old,
        // independent one.
        var gateGuard = new GateReleaseGuard();

        try
        {
            // Cancel and dispose the old CTS to prevent double-monitor bugs:
            // the old monitor's closure captured the old CTS, and both monitors
            // would receive RunCompletedMessage causing double Release/Decrement.
            try
            {
                await state.Cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // An EARLIER restart attempt that failed past the dispose below left this source
                // disposed while deliberately keeping the sub-agent registered. It is already cancelled
                // and about to be replaced, so there is nothing to cancel — but letting this throw would
                // abort every future restart here, permanently stranding an agent the directory still
                // advertises as addressable. The failure cleanup below tolerates it for the same reason.
            }

            // Observe the old RunTask/MonitorTask to avoid unobserved exceptions (must cancel first so
            // the task receives the cancellation signal). Bounded through AwaitBoundedTaskAsync for the
            // SAME reason DisposeAsync and CleanupFailedSpawnAsync are (#373/#396): cancellation is
            // requested but not guaranteed to be observed, so a run that ignores its token would
            // otherwise wedge this restart — and every caller behind it — forever (#404).
            if (state.RunTask != null)
            {
                await AwaitBoundedTaskAsync(state.RunTask, $"Old RunTask for sub-agent {state.AgentId}", "restart");
            }

            if (state.MonitorTask != null)
            {
                await AwaitBoundedTaskAsync(
                    state.MonitorTask,
                    $"Old MonitorTask for sub-agent {state.AgentId}",
                    "restart"
                );
            }

            state.Cts.Dispose();

            // Rebuild the provider pipeline when the previous run's owned provider was disposed at
            // completion OR its terminal disposal FAILED (poisoned): in both cases the provider must not
            // be reused — a failed disposal may have left it partially torn down. Also rebuild when a
            // previous restart attempt failed and disposed the live loop itself, which leaves this state
            // registered around an agent that can no longer accept a run.
            if (
                state.HasDisposedOwnedProviderAgent
                || state.OwnedProviderTerminalDisposeFailed
                || state.HasDisposedAgentLoop
            )
            {
                var previousAgent = state.Agent;
                var previousStore = state.Store;
                // The capability record is discarded here on purpose: the receipt that carried it was
                // returned to the caller when the sub-agent was first spawned, and a rebuild resolves
                // the SAME template and spawn arguments, so re-publishing it would say nothing new.
                var (replacementAgent, replacementStore, replacementOwnedProviderAgent, _, replacementRouting) =
                    await CreateSubAgentAsync(
                        state.AgentId,
                        state.Template,
                        state.ModelOverride,
                        state.AddTools,
                        state.RemoveTools,
                        state.ModelIntelligence,
                        state.AuthoritativeModelSelectionSource,
                        // The rebuilt agent is the same sub-agent, so it keeps the lineage captured
                        // when it was first spawned rather than acquiring a new one from whatever run
                        // happens to be in flight now.
                        state.Lineage,
                        state.Task,
                        state.Name,
                        // This rebuilds a FINISHED agent rather than starting a new one. Both pay the
                        // same construction cost, so it counts as a spawn AND is flagged, which is the
                        // only way a run's "how much of this was re-construction?" question is answerable.
                        reconstructed: true
                    );

                // Presentation-only: the replacement is now built and we are about to dispose the previous
                // instance (which ends any focused observer's stream). Mark the restart in flight BEFORE
                // that dispose so an observer whose stream ends on it deterministically waits for the
                // imminent swap's replacement signal (no timeout) instead of treating the end as a
                // backpressure drop. Cleared under the same lock by SwapLiveAgentAndSignalReplaced below.
                state.SignalRestartStarting();

                try
                {
                    await previousAgent.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Completed agent dispose failed before restart for sub-agent {AgentId}",
                        state.AgentId
                    );
                }

                if (
                    previousStore is IAsyncDisposable disposablePreviousStore
                    && !ReferenceEquals(previousStore, replacementStore)
                )
                {
                    try
                    {
                        await disposablePreviousStore.DisposeAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Completed store dispose failed before restart for sub-agent {AgentId}",
                            state.AgentId
                        );
                    }
                }

                // A disposed loop may still own a live provider. Release that ownership before
                // replacing its slot; the disposal guard also permits retry after a prior failure.
                if (state.OwnedProviderAgent is not null)
                {
                    try
                    {
                        await state.DisposeOwnedProviderAgentAsync();
                    }
                    catch (Exception ex)
                    {
                        // Retry failed a second time: we are about to overwrite the OwnedProviderAgent
                        // slot, which would drop this handle forever. Retain it for a best-effort dispose
                        // at manager teardown so a repeatedly-undisposable provider is accounted for
                        // rather than silently abandoned.
                        var undisposed = state.OwnedProviderAgent;
                        if (undisposed is not null)
                        {
                            _abandonedProviders.Add(undisposed);
                        }

                        _logger.LogWarning(
                            ex,
                            "Retry dispose of poisoned owned provider failed before restart for sub-agent {AgentId}; retained for cleanup at manager disposal",
                            state.AgentId
                        );
                    }
                }

                state.Store = replacementStore;
                state.SetOwnedProviderAgent(replacementOwnedProviderAgent);
                // Refresh the billed model: the characteristics factory was re-invoked for the replacement and is
                // not required to make the same UseParentModel/routing decision, so the effective model can differ
                // from the original run. Without this, descendant usage after a restart would be attributed to the
                // stale init-time model.
                state.EffectiveModelId = replacementRouting.EffectiveModelId;
                state.EffectiveModelIntelligence = replacementRouting.EffectiveModelIntelligence;
                state.ModelSelectionSource = replacementRouting.SelectionSource;
                state.RequestedReasoningEffort = replacementRouting.RequestedReasoningEffort;
                state.ShapedReasoningEffort = replacementRouting.ShapedReasoningEffort;

                // Presentation-only: atomically install the replacement as the live Agent AND wake any
                // external observer whose subscription was bound to the now-disposed previous instance so
                // it can re-subscribe to this replacement and keep following the child across the swap.
                // Setting Agent and signalling together (SwapLiveAgentAndSignalReplaced) means an observer's
                // SnapshotForObservation can never see a torn (agent, replaced-signal) pair. Never awaited
                // by the run/monitor/restart logic.
                state.SwapLiveAgentAndSignalReplaced(replacementAgent);
            }

            // Recover fresh loops before accepting a continuation, but never append persisted
            // history again to a reused loop that already owns the same conversation.
            if (state.Store != null && state.Agent is MultiTurnAgentBase agentBase)
            {
                await agentBase.RecoverHistoryIfNeededAsync(ct);
            }

            // Create new CTS and start the loop again
            state.Cts = new CancellationTokenSource();
            var cts = state.Cts;

            // Re-arm the lifecycle cancellation and open a new run generation for this epoch BEFORE the
            // restarted loop can report completion, so (a) injects into the new run link a fresh token
            // and (b) the Running publish below is generation-guarded against a fast completion.
            state.ResetLifecycleCts();
            var runGeneration = state.BeginRunGeneration();
            ConfigureRunAdmission(state, gateGuard);
            if (state.Agent is MultiTurnAgentLoop { SubAgentManager: { } childManager })
            {
                childManager.FinalReportGate = state.FinalReportGate;
            }

            state.RunTask = RunUnderActorScopeAsync(state.Agent, state.AgentId, state.Name, cts.Token);

            // Re-subscribe BEFORE sending to avoid subscribe-after-send race
            state.MonitorTask = MonitorSubAgentAsync(state, gateGuard, runGeneration, cts.Token);

            if (message is not null)
            {
                _ = await state.Agent.SendAsync([message], ct: ct);
            }

            // Publish Running as the final step of the restart transition, but skip it if the restarted
            // run already completed-and-disposed (a fast run can finish before this line executes):
            // resurrecting a terminal run to Running would let the next continuation inject through a
            // provider that terminal handling has already disposed.
            //
            // The collaboration directory is synced from the same guarded result. A restart that armed
            // Running while the directory still said "completed" would make the agent look terminal to
            // every other agent in the hierarchy, and a steer addressed to it would be refused for as
            // long as the restarted run lasted.
            long? runningEpoch = null;
            await state.RunTransition.WaitAsync(ct);
            try
            {
                if (state.TryArmRunning(runGeneration))
                {
                    SyncCollaborationStatus(state.AgentId, AgentCollaborationStatuses.Running);
                    runningEpoch = state.LifecycleEpoch;
                }
            }
            finally
            {
                _ = state.RunTransition.Release();
            }

            // Without this a host that dies during this run leaves the record saying the PREVIOUS run
            // finished, and a rebuilt parent would restore the child as finished over a transcript that
            // ends mid-run (#868). Not awaited: a slow store must not hold up the caller, the write logs
            // its own failure, and its epoch guard keeps it from overwriting a later terminal push.
            if (runningEpoch is { } epoch)
            {
                _ = PersistLifecycleStateAsync(state, epoch);
            }

            _logger.LogInformation(
                "Resumed sub-agent {AgentId} ({MessageLength} chars)",
                state.AgentId,
                (message as ICanGetText)?.GetText()?.Length ?? 0
            );
        }
        catch
        {
            // Cancel + observe any run/monitor tasks started before the failure (e.g.
            // agent.SendAsync threw after the new monitor was already subscribed) so they
            // don't leak as orphaned background work. Unlike a failed SpawnAsync, this agent
            // stays registered in _agents/_namesToIds: it is a pre-existing sub-agent whose
            // restart attempt failed, not a fresh, partially-registered one to roll back.
            try
            {
                await state.Cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // Already torn down by a racing path; nothing to cancel.
            }

            // Bounded for the same #404 reason as the success-path awaits above: a run/monitor that
            // ignores its token must not wedge this failure cleanup (and the disposal/restart awaiting
            // behind it) indefinitely.
            if (state.RunTask != null)
            {
                await AwaitBoundedTaskAsync(state.RunTask, $"RunTask for sub-agent {state.AgentId}", "restart cleanup");
            }

            if (state.MonitorTask != null)
            {
                await AwaitBoundedTaskAsync(
                    state.MonitorTask,
                    $"MonitorTask for sub-agent {state.AgentId}",
                    "restart cleanup"
                );
            }

            try
            {
                await state.Agent.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Agent dispose failed during restart cleanup for sub-agent {AgentId}",
                    state.AgentId
                );
            }

            // The live loop is now dead but this sub-agent deliberately stays registered, so the NEXT
            // restart must rebuild the pipeline rather than send into it. The owned-provider flags do
            // not cover this: a sub-agent on a BORROWED provider has no owned provider to mark, and a
            // dispose that itself threw leaves the provider guard back at Idle.
            state.MarkAgentLoopDisposed();

            try
            {
                await state.DisposeOwnedProviderAgentAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Provider dispose failed during restart cleanup for sub-agent {AgentId}",
                    state.AgentId
                );
            }

            // Idempotent: a no-op if the (now-observed) monitor's own finally already
            // released the slot first (both hold the SAME gateGuard instance created above).
            gateGuard.ReleaseOnce(_concurrencyGate);
            throw;
        }
    }

    /// <summary>
    /// Returns a read-only, point-in-time snapshot of every registered sub-agent. Presentation-only:
    /// it reads the live registry without mutating any state, never blocks, and is safe to call
    /// concurrently with spawn/send/dispose. A sub-agent added or removed after the snapshot is taken
    /// is simply not reflected in the returned list.
    /// </summary>
    public IReadOnlyList<SubAgentSnapshot> ListAgents()
    {
        var snapshots = new List<SubAgentSnapshot>(_agents.Count + _queuedSpawns.Count);
        foreach (var queued in _queuedSpawns.Values)
        {
            snapshots.Add(
                new SubAgentSnapshot(
                    AgentId: queued.AgentId,
                    Name: queued.EffectiveName,
                    TemplateName: queued.TemplateName,
                    Task: queued.Task,
                    Status: SubAgentStatus.Queued,
                    ThreadId: ChildThreadId(queued.AgentId),
                    LastActivityUtc: null,
                    TerminalAtUtc: null,
                    EffectiveModelId: null,
                    EffectiveModelIntelligence: null,
                    ModelSelectionSource: "pending",
                    RequestedReasoningEffort: null,
                    ShapedReasoningEffort: null
                )
            );
        }
        foreach (var state in _agents.Values)
        {
            snapshots.Add(
                new SubAgentSnapshot(
                    AgentId: state.AgentId,
                    Name: state.Name,
                    TemplateName: state.TemplateName,
                    Task: state.Task,
                    Status: state.Status,
                    ThreadId: state.Agent.ThreadId,
                    LastActivityUtc: GetLastActivityUtc(state),
                    TerminalAtUtc: state.TerminalAtUtc,
                    EffectiveModelId: state.EffectiveModelId,
                    EffectiveModelIntelligence: state.EffectiveModelIntelligence,
                    ModelSelectionSource: state.ModelSelectionSource,
                    RequestedReasoningEffort: state.RequestedReasoningEffort,
                    ShapedReasoningEffort: state.ShapedReasoningEffort,
                    FailureCode: state.FailureCode
                )
            );
        }

        return snapshots;
    }

    /// <summary>
    /// Classifies whether <paramref name="status"/> is a terminal lifecycle status
    /// (<see cref="SubAgentStatus.Completed"/>, <see cref="SubAgentStatus.Error"/>, or
    /// <see cref="SubAgentStatus.Stopped"/>) as opposed to <see cref="SubAgentStatus.Running"/>. Gives
    /// callers reading <see cref="ListAgents"/> snapshots (e.g. a review-completion source) a single
    /// canonical classification instead of each re-deriving the 3-of-4-case terminal set.
    /// </summary>
    public static bool IsTerminal(SubAgentStatus status) =>
        status is SubAgentStatus.Completed or SubAgentStatus.Error or SubAgentStatus.Stopped;

    /// <summary>
    /// Derives the timestamp of the newest buffered turn for <paramref name="state"/>, or null when
    /// the buffer is empty. The buffer is a lock-free <see cref="ConcurrentQueue{T}"/>;
    /// snapshotting it with <c>ToArray</c> gives a consistent view even while the monitor enqueues.
    /// </summary>
    private static DateTimeOffset? GetLastActivityUtc(SubAgentState state)
    {
        var turns = state.TurnBuffer.ToArray();
        if (turns.Length == 0)
        {
            return null;
        }

        var newest = turns[0].Timestamp;
        for (var i = 1; i < turns.Length; i++)
        {
            if (turns[i].Timestamp > newest)
            {
                newest = turns[i].Timestamp;
            }
        }

        return newest;
    }

    /// <summary>
    /// Non-throwing resolve of a single sub-agent by its id or caller-supplied name, for a
    /// presentation seam that needs the live instance (e.g. to subscribe to its output). Returns
    /// false (with <paramref name="agent"/> set to null) when the target matches no registered
    /// sub-agent, so a caller can distinguish "not ours" without catching exceptions. Read-only: it
    /// does not alter any sub-agent state.
    /// </summary>
    /// <param name="target">The sub-agent id or its caller-supplied name.</param>
    /// <param name="agent">The resolved live instance on success; null otherwise.</param>
    /// <returns>True if a registered sub-agent was resolved; false otherwise.</returns>
    public bool TryGetAgent(string target, out IMultiTurnAgent? agent)
    {
        if (TryResolveAgentId(target, out var agentId) && _agents.TryGetValue(agentId, out var state))
        {
            agent = state.Agent;
            return true;
        }

        agent = null;
        return false;
    }

    /// <summary>
    /// Presentation-only observation seam that streams a single sub-agent's output and transparently
    /// follows the child across an owned-provider restart's instance swap — so a focused viewer keeps
    /// receiving frames when a finished child is relayed a follow-up (which disposes the old loop and
    /// installs a fresh one). It NEVER drives, restarts, or otherwise mutates execution: it only
    /// subscribes to whatever the child's CURRENT live instance is and re-subscribes when that instance
    /// is replaced.
    /// <para>
    /// Each iteration captures the state's replacement signal BEFORE subscribing to the current instance
    /// (order matters: capturing the signal first means a swap racing between capture and subscribe is
    /// not lost), yields that instance's messages until its stream ends (an owned-provider restart
    /// disposes it, or cancellation), then awaits the replacement — re-subscribing to the new instance,
    /// or ending when the child was torn down (<c>null</c>), pruned, or the caller cancelled. A borrowed-
    /// provider child never swaps instances, so it simply streams the one loop until cancellation.
    /// </para>
    /// </summary>
    /// <param name="target">The sub-agent id or its caller-supplied name.</param>
    /// <param name="ct">Cancellation token; cancelling ends the enumeration.</param>
    /// <returns>An async stream of the child's messages spanning any owned-provider restart swaps.</returns>
    public async IAsyncEnumerable<IMessage> SubscribeToAgentAcrossRestartsAsync(
        string target,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        while (!ct.IsCancellationRequested)
        {
            // Re-resolve at the loop top so a swap (or teardown) between iterations is observed against
            // the live registry rather than a stale handle.
            if (!TryResolveAgentId(target, out var id) || !_agents.TryGetValue(id, out var state))
            {
                yield break;
            }

            // Capture the live instance AND its replacement signal in ONE atomic snapshot so a swap that
            // lands between the two reads can never pair a signal from one restart epoch with an agent from
            // another (torn read). The signal is captured BEFORE subscribing so a swap between snapshot and
            // the SubscribeAsync below is delivered via `replaced` rather than lost.
            var (current, replaced) = state.SnapshotForObservation();

            await foreach (var msg in SubscribeUntilDisposedAsync(current, ct))
            {
                yield return msg;
            }

            if (ct.IsCancellationRequested)
            {
                yield break;
            }

            // The current instance's stream ended without cancellation. Four causes:
            //  (a) an owned-provider restart disposed it (SignalRestartStarting set the restart flag
            //      BEFORE that dispose, and the swap completes `replaced` with the new instance),
            //  (b) the manager tore it down (completes `replaced` with null),
            //  (c) a slow-subscriber backpressure DROP removed our subscriber while the instance is
            //      still alive (MultiTurnAgentBase.PublishToSubscriber) — which never fires `replaced`
            //      and sets no restart flag, or
            //  (d) it was ALREADY disposed when we subscribed — the restart's dispose runs before its
            //      swap, so the registry hands out the old instance for that window and the admission
            //      gate rejects the subscribe (see SubscribeUntilDisposedAsync). That is the same
            //      transition as (a), one step earlier.
            // DecideAfterStreamEnd distinguishes these deterministically, under the same lock the swap and
            // teardown use, with NO elapsed-time heuristic: a restart/teardown (a)/(b)/(d) yields
            // AwaitReplacement (wait for the definitive signal, however long the dispose+cleanup takes); a
            // drop (c) yields EndStream so the socket closes and the client reconnects + replays.
            var decision = state.DecideAfterStreamEnd(replaced);
            ObservationDecidedForTest?.Invoke(decision);
            if (decision == ObservationContinuation.EndStream)
            {
                yield break;
            }

            // A restart is in flight or already signalled: await the replacement bounded ONLY by the
            // caller's connection lifetime (ct), never by a fixed timeout. A slow restart therefore keeps
            // the focus stream attached instead of tearing a valid stream down.
            IMultiTurnAgent? next;
            try
            {
                next = await replaced.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }

            if (next is null)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Streams one instance's messages for the observation seam above, treating "this instance is
    /// disposed" as an ordinary END of that instance's stream rather than a failure.
    /// <para>
    /// A restart disposes the previous loop BEFORE swapping the replacement in, so for that window the
    /// registry still hands out the old instance and
    /// <see cref="MultiTurnAgentBase.SubscribeAsync(CancellationToken)"/>'s admission gate answers a subscribe with
    /// <see cref="ObjectDisposedException"/> — surfacing at the first <c>MoveNextAsync</c>, since the
    /// iterator is lazy. Letting that escape would reach the client as a hard stream failure (the
    /// WebSocket layer turns any non-cancellation fault into <c>subagent_stream_failed</c> plus an
    /// abnormal close) for a child that is merely between instances. Ending the stream instead feeds
    /// the caller's existing <c>DecideAfterStreamEnd</c>/replacement logic, which is already the right
    /// answer for a stream that ended because the instance went away.
    /// </para>
    /// <para>
    /// Only <see cref="ObjectDisposedException"/> is absorbed: cancellation and every other fault still
    /// propagate unchanged. The explicit enumerator loop exists because C# forbids <c>yield return</c>
    /// inside a <c>try</c> that has a <c>catch</c>.
    /// </para>
    /// </summary>
    private static async IAsyncEnumerable<IMessage> SubscribeUntilDisposedAsync(
        IMultiTurnAgent agent,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        await using var messages = agent.SubscribeAsync(ct).GetAsyncEnumerator(ct);

        while (true)
        {
            bool moved;
            try
            {
                moved = await messages.MoveNextAsync();
            }
            catch (ObjectDisposedException)
            {
                yield break;
            }

            if (!moved)
            {
                yield break;
            }

            yield return messages.Current;
        }
    }

    /// <summary>
    /// Check the status and recent activity of a sub-agent, by id or by the name it answers to.
    /// </summary>
    public string Peek(string target) =>
        TryPeek(target, out var status)
            ? status
            : throw new ArgumentException($"Unknown sub-agent '{target}'.", nameof(target));

    /// <summary>
    /// Non-throwing variant of <see cref="Peek"/>: returns <c>false</c> (with an empty status) when
    /// <paramref name="target"/> matches no tracked sub-agent, so a caller (e.g. the CheckAgent tool) can
    /// return a helpful "unknown agent" result to the model instead of surfacing a tool-execution error.
    /// </summary>
    /// <param name="target">
    /// An agent id OR the name the agent answers to, resolved by the same rules messaging uses. Ids-only
    /// was the inconsistency this closes: SendMessage took a name and CheckAgent/WaitAgent did not, so a
    /// model that had just messaged `reviewer` was told `reviewer` did not exist when it checked on it —
    /// and WaitAgent refused a name its own wait (ObserveTargetCompletionAsync) would have accepted.
    /// </param>
    /// <param name="status">The status document, or empty when nothing matched.</param>
    public bool TryPeek(string target, out string status)
    {
        var agentId = TryResolveAgentId(target, out var resolved) ? resolved : target;

        if (_queuedSpawns.TryGetValue(agentId, out var queued))
        {
            status = JsonSerializer.Serialize(
                new
                {
                    agent_id = queued.AgentId,
                    name = queued.EffectiveName,
                    status = "queued",
                    template = queued.TemplateName,
                    task = queued.Task,
                    recent_turns = Array.Empty<object>(),
                    last_result = (string?)null,
                    send_to_parent_failed = false,
                    send_to_parent_error = (string?)null,
                }
            );
            return true;
        }

        if (!_agents.TryGetValue(agentId, out var state))
        {
            status = string.Empty;
            return false;
        }

        // Get the last 3 turns from the buffer
        var recentTurns = state
            .TurnBuffer.ToArray()
            .TakeLast(3)
            .Select(t => new
            {
                type = t.MessageType,
                tool = t.ToolName,
                tool_args = t.ToolArgsPreview,
                text = t.TextPreview,
                time = t.Timestamp.ToString("o"),
            })
            .ToArray();

        status = JsonSerializer.Serialize(
            new
            {
                agent_id = agentId,
                name = state.Name,
                status = state.Status.ToString().ToLowerInvariant(),
                template = state.TemplateName,
                task = state.Task,
                recent_turns = recentTurns,
                last_result = state.LastResult,
                send_to_parent_failed = state.SendToParentFailed,
                send_to_parent_error = state.SendToParentError,
            }
        );
        return true;
    }

    /// <summary>The ids of the sub-agents currently tracked, so an unknown-id CheckAgent can tell the model
    /// which ids are actually valid (the Agent tool returns short ids; a mismatched/hallucinated id is the
    /// common cause of an "unknown agent" check).</summary>
    public IReadOnlyCollection<string> KnownAgentIds() => [.. _agents.Keys, .. _queuedSpawns.Keys];

    /// <summary>The same sub-agents, each paired with the NAME it answers to, for the messages that ask
    /// the model "who did you mean?". A name-less agent reports its own id as its name, so the caller
    /// never has to decide what to print for one.</summary>
    /// <remarks>
    /// A queued spawn carries its granted name from admission, which is why it belongs here at all: a
    /// model that has just read a spawn receipt and immediately checks on the agent is checking on one
    /// that may still be waiting for capacity, and a roster that omitted it would deny the very name the
    /// receipt just handed out.
    /// </remarks>
    public IReadOnlyList<(string AgentId, string Name)> KnownAgents() =>
        [
            .. _agents.Select(kv => (kv.Key, kv.Value.Name ?? kv.Key)),
            .. _queuedSpawns.Select(kv => (kv.Key, kv.Value.EffectiveName)),
        ];

    /// <summary>
    /// Observes a direct child's completion by id OR name, including one still waiting in the defer
    /// queue (which <see cref="ObserveCompletionAsync"/> cannot see, because a queued spawn has no
    /// state yet). Non-destructive in the same way: cancelling the wait leaves the child running.
    /// </summary>
    /// <exception cref="ArgumentException">No child of this manager matches <paramref name="target"/>.</exception>
    public async Task<string> ObserveTargetCompletionAsync(string target, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);

        if (!TryResolveAgentId(target, out var agentId))
        {
            throw new ArgumentException($"Unknown agent '{target}'.", nameof(target));
        }

        QueuedSpawn? queued;
        lock (_spawnQueue)
        {
            _ = _queuedSpawns.TryGetValue(agentId, out queued);
        }

        if (queued is null)
        {
            return await ObserveCompletionAsync(agentId, ct);
        }

        // Still queued: wait for the pump to start it, then for the run it starts. Both waits honour
        // the caller's token, so abandoning the wait never disturbs the spawn itself.
        var started = await queued.StateReady.Task.WaitAsync(ct);
        return await started.Completion.Task.WaitAsync(ct);
    }

    /// <summary>
    /// Performs a batch observation of sub-agents matching the given targets (agent IDs or names).
    /// Returns one typed entry per input (in order, preserving duplicates and unknowns) with resolved
    /// identity, status, recent turn snapshots, and summary counts.
    /// </summary>
    public SubAgentObservationBatch CheckAgents(IReadOnlyList<string> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var entries = new List<SubAgentObservationEntry>(targets.Count);

        foreach (var target in targets)
        {
            var entry = SnapshotObservationEntry(target);
            entries.Add(entry);
        }

        return new SubAgentObservationBatch { Entries = entries.AsReadOnly() };
    }

    /// <summary>
    /// Creates a single typed observation entry for the given target (agent ID or name).
    /// Returns a populated entry if the target resolves to a known sub-agent; otherwise
    /// returns an entry with "not_found" status and null AgentId.
    /// </summary>
    private SubAgentObservationEntry SnapshotObservationEntry(string target)
    {
        // Try to resolve the target to an agent ID (ID first, then name)
        if (!TryResolveAgentId(target, out var agentId))
        {
            // Unknown target: return a minimal not_found entry
            return new SubAgentObservationEntry
            {
                Target = target,
                AgentId = null,
                Name = null,
                Status = "not_found",
                TemplateName = null,
                Task = null,
                RecentTurns = [],
                LastResult = null,
                SendToParentFailed = false,
                SendToParentError = null,
            };
        }

        if (_queuedSpawns.TryGetValue(agentId, out var queued))
        {
            return new SubAgentObservationEntry
            {
                Target = target,
                AgentId = queued.AgentId,
                Name = queued.EffectiveName,
                Status = "queued",
                TemplateName = queued.TemplateName,
                Task = queued.Task,
                RecentTurns = [],
                LastResult = null,
                SendToParentFailed = false,
                SendToParentError = null,
            };
        }

        // Resolved: fetch the state and build a complete entry
        if (!_agents.TryGetValue(agentId, out var state))
        {
            // Shouldn't happen (TryResolveAgentId checks both registries), but handle defensively
            return new SubAgentObservationEntry
            {
                Target = target,
                AgentId = null,
                Name = null,
                Status = "not_found",
                TemplateName = null,
                Task = null,
                RecentTurns = [],
                LastResult = null,
                SendToParentFailed = false,
                SendToParentError = null,
            };
        }

        // Build the typed snapshots for the recent turns
        var recentTurns = state
            .TurnBuffer.ToArray()
            .TakeLast(3)
            .Select(t => new SubAgentTurnSnapshot(
                MessageType: t.MessageType,
                ToolName: t.ToolName,
                ToolArgsPreview: t.ToolArgsPreview,
                TextPreview: t.TextPreview,
                Timestamp: t.Timestamp
            ))
            .ToList()
            .AsReadOnly();

        return new SubAgentObservationEntry
        {
            Target = target,
            AgentId = agentId,
            Name = state.Name,
            Status = state.Status.ToString().ToLowerInvariant(),
            TemplateName = state.TemplateName,
            Task = state.Task,
            RecentTurns = recentTurns,
            LastResult = state.LastResult,
            SendToParentFailed = state.SendToParentFailed,
            SendToParentError = state.SendToParentError,
        };
    }

    /// <summary>
    /// Observes a sub-agent's completion by id, returning its final text (or throwing its
    /// <see cref="SubAgentExecutionException"/> on failure). Used by the sample-app
    /// SubAgentCompletionTriggerSource so a Wait can observe a background sub-agent.
    /// <para>
    /// Observation is NON-DESTRUCTIVE: if the caller's <paramref name="ct"/> fires, this stops
    /// observing (throws <see cref="OperationCanceledException"/>) but leaves the sub-agent's own
    /// run untouched — unlike <see cref="AwaitCompletionAsync"/> (the synchronous-spawn path), which
    /// cancels the sub-agent when the parent turn is abandoned. A trigger observing a
    /// fire-and-forget background sub-agent must leave it running so its automatic relay can resume
    /// if the wait is cancelled.
    /// </para>
    /// </summary>
    public Task<string> ObserveCompletionAsync(string agentId, CancellationToken ct)
    {
        if (!_agents.TryGetValue(agentId, out var state))
        {
            throw new ArgumentException($"Unknown agent ID '{agentId}'.", nameof(agentId));
        }

        // Await the completion latch directly. On caller-cancel this throws without touching
        // state.Cts, so the sub-agent's run + monitor keep going and its relay resumes.
        return state.Completion.Task.WaitAsync(ct);
    }

    /// <summary>
    /// Sets whether a specific sub-agent's completion is automatically relayed to the parent.
    /// <para>
    /// RACY against a completion landing concurrently: the check-then-act an observer needs is two
    /// steps here, and losing that race delivers the result twice (relay + trigger). An observer
    /// suppressing the relay so it can deliver the result itself must use
    /// <see cref="TrySuppressCompletionRelay"/> / <see cref="RestoreCompletionRelay"/> instead,
    /// which decide atomically against <c>HandleRunCompletionAsync</c>. This setter remains for
    /// callers that own the sub-agent's lifetime outright (spawn-time configuration).
    /// </para>
    /// </summary>
    public void SetNotifyParentOnCompletion(string agentId, bool value)
    {
        if (!_agents.TryGetValue(agentId, out var state))
        {
            throw new ArgumentException($"Unknown agent ID '{agentId}'.", nameof(agentId));
        }

        state.NotifyParentOnCompletion = value;
    }

    /// <summary>
    /// Suppresses a sub-agent's automatic completion relay on behalf of an observer that will
    /// deliver the result itself, atomically with respect to the completion that may be landing
    /// right now. Returns <c>false</c> when the relay has ALREADY been dispatched: the parent has
    /// the result, so the observer must not arm (a second delivery would duplicate it).
    /// </summary>
    /// <exception cref="ArgumentException">The agent id is unknown.</exception>
    public bool TrySuppressCompletionRelay(string agentId)
    {
        if (!_agents.TryGetValue(agentId, out var state))
        {
            throw new ArgumentException($"Unknown agent ID '{agentId}'.", nameof(agentId));
        }

        return state.TrySuppressCompletionRelay();
    }

    /// <summary>
    /// Restores a sub-agent's automatic completion relay after an observer gives up before the
    /// completion landed, so a cancelled/timed-out wait never strands the eventual result. A no-op
    /// once the relay has been dispatched.
    /// </summary>
    /// <exception cref="ArgumentException">The agent id is unknown.</exception>
    public void RestoreCompletionRelay(string agentId)
    {
        if (!_agents.TryGetValue(agentId, out var state))
        {
            throw new ArgumentException($"Unknown agent ID '{agentId}'.", nameof(agentId));
        }

        state.RestoreCompletionRelay();
    }

    /// <summary>
    /// Get the list of available template names.
    /// </summary>
    public IReadOnlyList<string> GetTemplateNames()
    {
        return _source.Templates.Keys.ToList().AsReadOnly();
    }

    /// <summary>
    /// Snapshot the tools this manager hands down on a spawn: the already-filtered inheritable
    /// contracts (they exclude the parent loop's <see cref="SubAgentOptions.NonInheritedToolNames"/>
    /// and the Agent-family tools) paired with the handler map they resolve against. Used by a
    /// WorkflowAgent controller to inherit a non-WorkflowAgent ancestor's tools transparently — see
    /// <see cref="InheritableToolSnapshot"/> and <see cref="SubAgentOptions.ExternalInheritableTools"/>.
    /// </summary>
    public InheritableToolSnapshot GetInheritableToolSnapshot() =>
        new(_parentContracts, new ReadOnlyDictionary<string, ToolHandler>(_parentHandlers));

    public async ValueTask DisposeAsync()
    {
        lock (_spawnQueue)
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            {
                return;
            }
        }

        // Stop the defer-queue pump FIRST so it can't register a new sub-agent into _agents while we
        // tear the collection down below. Cancelling _pumpCts unblocks the pump's WaitAsync calls; the
        // pump then faults any still-queued spawns (so a foreground caller unblocks) and exits.
        try
        {
            await _pumpCts.CancelAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cancel sub-agent spawn pump during disposal");
        }

        // Bounded (#373, widened): an unbounded await here would let a pump wedged behind a stuck
        // spawn-cleanup (see CleanupFailedSpawnAsync's own bounded awaits below) hang DisposeAsync
        // forever, even though the pump's own cancellation was already requested above.
        await AwaitBoundedTaskAsync(_pumpTask, "the sub-agent spawn pump", "disposal");

        foreach (var (_, state) in _agents)
        {
            if (!IsTerminal(state.Status))
            {
                state.FinalReportGate?.Fail();
            }

            // Settle a child that is still Running/Queued BEFORE anything below can fail or hang. Its run
            // will never reach a terminal transition of its own — the host is going away — so without
            // this nothing ever stamps a terminal status onto its persisted metadata, and every later
            // reader (including one in a brand-new process) keeps seeing `running` for an agent that
            // stopped existing when the process did.
            //
            // BOUNDED for the same reason every other await on this path is: a slow or wedged store must
            // degrade host shutdown into a logged warning, never hang it. A push abandoned by that bound
            // (or swallowed inside PersistLifecycleStateAsync) leaves disk still saying `running`, which
            // is acceptable ONLY because the read side is the backstop: a persisted in-flight child with
            // no live in-memory state is projected as interrupted rather than running
            // (SubAgentSummary.AsRetained, applied to the persisted roster in AgentHierarchyService).
            if (state.TryMarkStoppedAtShutdown(ShutdownFailureCode, out var shutdownEpoch))
            {
                await AwaitBoundedTaskAsync(
                    PersistLifecycleStateAsync(state, shutdownEpoch),
                    $"terminal status push for sub-agent {state.AgentId}",
                    "disposal"
                );
            }

            // Each step is isolated to prevent cascading failures:
            // if StopAsync throws, we still await tasks, dispose the agent, etc.
            try
            {
                await state.Cts.CancelAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CancelAsync failed for sub-agent {AgentId}", state.AgentId);
            }

            try
            {
                await state.Agent.StopAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "StopAsync failed for sub-agent {AgentId}", state.AgentId);
            }

            // Await background tasks to ensure clean shutdown. Bounded (#373): CancelAsync and
            // StopAsync above already requested this, but neither GUARANTEES it -- a task that ignores
            // its token would otherwise hang DisposeAsync, and every real host shutting down behind it,
            // forever.
            if (state.RunTask != null)
            {
                await AwaitBoundedTaskAsync(state.RunTask, $"RunTask for sub-agent {state.AgentId}", "disposal");
            }

            if (state.MonitorTask != null)
            {
                await AwaitBoundedTaskAsync(
                    state.MonitorTask,
                    $"MonitorTask for sub-agent {state.AgentId}",
                    "disposal"
                );
            }

            try
            {
                await state.Agent.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DisposeAsync failed for sub-agent {AgentId}", state.AgentId);
            }

            // Presentation-only: the agent's dispose above ends any external observer's current
            // subscription; signal null so an observer that then awaits the replacement unblocks and
            // ends cleanly instead of hanging for a swap that will never come. Never affects execution.
            state.SignalAgentReplaced(null);

            try
            {
                await state.DisposeOwnedProviderAgentAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Provider dispose failed for sub-agent {AgentId}", state.AgentId);
            }

            try
            {
                state.Cts.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CTS dispose failed for sub-agent {AgentId}", state.AgentId);
            }

            if (state.Store is IAsyncDisposable disposableStore)
            {
                try
                {
                    await disposableStore.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Store dispose failed for sub-agent {AgentId}", state.AgentId);
                }
            }
        }

        // What each agent had actually done, read before the registry is cleared. Retiring everything as
        // `stopped` was wrong for the agents that had already finished: disposal stops nothing about
        // them, and the identity wiring flushes the roster AFTER this sweep, so the word persisted for a
        // completed agent was never `completed`. That word is what the next process has to say about
        // the agent, and `stopped` is the one that says nothing. Only an agent still in flight — or one
        // that never ran, which is not in _agents at all — is stopped by disposal.
        var terminalStatuses = _agents.Values.ToDictionary(
            state => state.AgentId,
            state => ToCollaborationStatus(state.Status),
            StringComparer.Ordinal
        );

        _agents.Clear();
        _namesToIds.Clear();

        // The agents this manager owned no longer exist, so give the collaboration back their slots and
        // stop advertising them as reachable. Snapshot the keys first: retirement mutates _admissions.
        foreach (var agentId in _admissions.Keys.ToArray())
        {
            RetireAgent(agentId, terminalStatuses.GetValueOrDefault(agentId, AgentCollaborationStatuses.Stopped));
        }

        // Best-effort final dispose of providers whose in-restart retry disposal also failed; their state
        // slots were overwritten by replacements, so this is their last cleanup opportunity.
        foreach (var abandoned in _abandonedProviders)
        {
            try
            {
                if (abandoned is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync();
                }
                else if (abandoned is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Abandoned owned-provider dispose failed at manager disposal");
            }
        }

        _concurrencyGate.Dispose();

        // Drain any spawns still queued at teardown (the pump above already faults those it dequeued;
        // this covers a race where an enqueue landed after the pump exited) so a foreground caller
        // blocked on StateReady unblocks with cancellation instead of hanging, then dispose the
        // defer-queue primitives. Routed through CancelQueuedSpawn for the same reason as the pump's
        // own tail drain: it must hand back the root-wide capacity lease too, not just unblock the
        // caller. RetireAgent is idempotent, so this is harmless even for an entry the
        // _admissions sweep above already retired.
        lock (_spawnQueue)
        {
            while (_spawnQueue.TryDequeue(out var pending))
            {
                CancelQueuedSpawn(pending, CancellationToken.None);
            }
        }

        _queueSignal.Dispose();
        _pumpCts.Dispose();
    }

    /// <summary>
    /// Awaits <paramref name="task"/>, but never past <see cref="PerAgentBackgroundTaskDisposeCeiling"/>
    /// (or its test override). A task still running once the ceiling passes is abandoned rather than
    /// awaited further, so one wedged background task cannot hang whatever is currently awaiting it --
    /// and, transitively, whatever process sits behind that (see the field doc for every current
    /// caller: <see cref="DisposeAsync"/>'s per-agent loop and its own pump await, plus
    /// <see cref="CleanupFailedSpawnAsync"/>).
    /// </summary>
    /// <param name="task">The background task to bound.</param>
    /// <param name="subject">
    /// Human-readable identification of <paramref name="task"/> for the warning log, e.g.
    /// <c>"RunTask for sub-agent abc123"</c> or <c>"the sub-agent spawn pump"</c>.
    /// </param>
    /// <param name="context">
    /// What operation this await is part of, for the warning log, e.g. <c>"disposal"</c> or
    /// <c>"spawn cleanup"</c>.
    /// </param>
    private async Task AwaitBoundedTaskAsync(Task task, string subject, string context)
    {
        var ceiling = TestPerAgentBackgroundTaskDisposeCeiling ?? PerAgentBackgroundTaskDisposeCeiling;
        try
        {
            await task.WaitAsync(ceiling);
        }
        catch (OperationCanceledException)
        {
            // Expected: the caller already requested cancellation against this task before awaiting it
            // here (state.Cts.CancelAsync(), and on the dispose path a preceding bounded StopAsync too).
        }
        catch (TimeoutException)
        {
            // Deliberately unconditional, NOT `when (!task.IsCompleted)`: a filter there would race the
            // task's own completion against WaitAsync's timeout firing. If the task faults in the
            // window between the timeout elapsing and the filter evaluating, IsCompleted flips true (a
            // fault counts as completed) before the filter runs, so the filter reads false and the
            // exception falls through to the generic catch (Exception ex) below -- but ex there is
            // bound to this SAME stale TimeoutException, not the task's real fault, so the actual
            // failure reason is silently discarded from the log rather than reported. Catching
            // unconditionally and branching on the task's terminal state INSIDE the catch body observes
            // whichever outcome actually won the race, instead of gambling on which one the filter saw.
            if (task.IsCompleted)
            {
                if (task.Exception is { } raceFault)
                {
                    _logger.LogWarning(
                        raceFault,
                        "{Subject} faulted right as its {CeilingSeconds}s ceiling was about to abandon "
                            + "it during {Context}",
                        subject,
                        ceiling.TotalSeconds,
                        context
                    );
                }

                // Else: the task cancelled rather than faulted in that same window -- expected, same as
                // the OperationCanceledException branch above, nothing to log.
                return;
            }

            _logger.LogWarning(
                "{Subject} did not complete within {CeilingSeconds}s of {Context}; abandoning it so "
                    + "the caller can proceed.",
                subject,
                ceiling.TotalSeconds,
                context
            );

            // The abandoned task outlives this await. Observe whatever it eventually does so a later
            // fault cannot surface as an unobserved-task exception on the finalizer thread, attributed
            // to unrelated code -- Task.WaitAsync does NOT mark the source task's fault observed.
            _ = task.ContinueWith(
                static (t, state) =>
                {
                    if (t.Exception is not { } fault)
                    {
                        return;
                    }

                    var (logger, subjectText) = ((ILogger, string))state!;
                    logger.LogWarning(fault, "{Subject} faulted after it was already abandoned", subjectText);
                },
                (_logger, subject),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Subject} faulted during {Context}", subject, context);
        }
    }

    /// <summary>
    /// The store the root's ordinal counter (#705) is persisted through: the same host-supplied factories a
    /// child transcript resolves against, asked for the ROOT thread — a provenance-aware factory is handed a
    /// null parent so it stamps nothing (the root is nobody's child). Null when the host wired no store, in
    /// which case ordinals are numbered in-process only. A template's own factory is deliberately not
    /// consulted: it scopes one template's transcripts, not the conversation.
    /// </summary>
    private static IConversationStore? ResolveOrdinalStore(SubAgentOptions options, string? rootThreadId)
    {
        if (string.IsNullOrWhiteSpace(rootThreadId))
        {
            return null;
        }

        return options.DefaultConversationStoreFactory?.Invoke(rootThreadId)
            ?? options.ProvenanceAwareConversationStoreFactory?.Invoke(rootThreadId, null, _ => null);
    }

    /// <summary>
    /// Resolves the conversation store for a spawned child. A template's own
    /// <see cref="SubAgentTemplate.ConversationStoreFactory"/> wins; otherwise the provenance-aware host
    /// factory (#275) is preferred, invoked with THIS manager's own identity — the child's real parent
    /// thread (<see cref="AgentLineage.ParentThreadId"/> is this manager's parent thread) and a describe
    /// callback over this manager's own live roster — so a grandchild is attributed to its actual parent
    /// and its snapshot resolves here, not against a root captured once. The describe is a LIVE callback
    /// resolved at metadata-write time, not now: the child is not yet registered when its store is built,
    /// but it is by the time the store first persists. Falls back to the plain
    /// <see cref="SubAgentOptions.DefaultConversationStoreFactory"/> for hosts that set only that one.
    /// </summary>
    private IConversationStore? ResolveChildStore(string agentId, SubAgentTemplate template, AgentLineage lineage)
    {
        var childThreadId = ChildThreadId(agentId);

        if (template.ConversationStoreFactory is { } templateStoreFactory)
        {
            return templateStoreFactory.Invoke(childThreadId);
        }

        if (_options.ProvenanceAwareConversationStoreFactory is { } provenanceStoreFactory)
        {
            return provenanceStoreFactory.Invoke(
                childThreadId,
                lineage.ParentThreadId,
                queryThreadId =>
                    ListAgents()
                        .FirstOrDefault(snapshot =>
                            string.Equals(snapshot.ThreadId, queryThreadId, StringComparison.Ordinal)
                        )
            );
        }

        return _options.DefaultConversationStoreFactory?.Invoke(childThreadId);
    }

    /// <summary>
    /// A spawn deferred because the concurrency pool was full when <see cref="SpawnAsync"/> ran. It
    /// carries everything the pump needs to build the agent later, plus <see cref="StateReady"/> — a
    /// bridge the pump completes with the live <see cref="SubAgentState"/> so a FOREGROUND (blocking)
    /// caller that is awaiting the queued spawn can then await its completion. A BACKGROUND caller does
    /// not await <see cref="StateReady"/> (it already returned a "queued" receipt); its result is relayed
    /// to the parent via the normal <c>NotifyParentOnCompletion</c> path once the pump starts it.
    /// </summary>
    private sealed record QueuedSpawn
    {
        public required string AgentId { get; init; }
        public required string EffectiveName { get; init; }
        public required string TemplateName { get; init; }
        public required SubAgentTemplate Template { get; init; }
        public required string Task { get; init; }
        public required bool RunInBackground { get; init; }
        public string? Model { get; init; }
        public string[]? AddTools { get; init; }
        public string[]? RemoveTools { get; init; }
        public int? ModelIntelligence { get; init; }
        public string? ModelSelectionSource { get; init; }
        public required AgentLineage Lineage { get; init; }
        public CancellationToken CallerCancellation { get; init; }
        public FinalReportCompletionGate? FinalReportGate { get; init; }

        /// <summary>
        /// The capability this spawn is PROJECTED to have (#671). A queued spawn has no loop yet, so
        /// its receipt cannot report a registered toolset — but it must not report an empty one either.
        /// </summary>
        public required SpawnCapabilityRecord SpawnCapability { get; init; }

        // RunContinuationsAsynchronously so the pump thread that completes this never inline-runs a
        // foreground caller's AwaitCompletionAsync continuation while it should be moving to the next
        // queued spawn.
        public TaskCompletionSource<SubAgentState> StateReady { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private SubAgentModelRouting BuildRouting(
        SubAgentTemplate template,
        string? modelOverride,
        int? modelIntelligence,
        string? tierResolvedModel,
        string? effectiveModelId,
        ReasoningEffort? requestedReasoningEffort = null,
        string? shapedReasoningEffort = null,
        string? modelSelectionSource = null
    )
    {
        var requestedEffort = requestedReasoningEffort?.ToString().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(modelOverride))
        {
            return new SubAgentModelRouting(
                effectiveModelId,
                null,
                modelSelectionSource ?? "spawn-model",
                requestedEffort,
                shapedReasoningEffort
            );
        }

        if (modelIntelligence is { } spawnTier && tierResolvedModel is not null)
        {
            return new SubAgentModelRouting(
                effectiveModelId,
                spawnTier,
                modelSelectionSource ?? "spawn-tier",
                requestedEffort,
                shapedReasoningEffort
            );
        }

        // The operator's conversation-wide default, ABOVE the template's own frontmatter. See
        // SubAgentOptions.DefaultSubAgentModelId for why that ordering: the template is authored in a
        // workspace the operator does not control, so letting it win would silently override the model the
        // operator configured and pays for. Reported under its own label because "the configured model won"
        // and "nothing was configured, so the child inherited the parent" were previously indistinguishable
        // in the record — which is exactly how this knob stayed inert without anyone noticing (#529).
        if (!string.IsNullOrWhiteSpace(_options.DefaultSubAgentModelId))
        {
            return new SubAgentModelRouting(
                effectiveModelId,
                null,
                "conversation-default",
                requestedEffort,
                shapedReasoningEffort
            );
        }

        if (template.IsModelExplicitlySelected)
        {
            return new SubAgentModelRouting(
                effectiveModelId,
                null,
                "template-model",
                requestedEffort,
                shapedReasoningEffort
            );
        }

        if (template.IsModelTierResolved)
        {
            return new SubAgentModelRouting(
                effectiveModelId,
                template.ModelIntelligence,
                "template-tier",
                requestedEffort,
                shapedReasoningEffort
            );
        }

        return new SubAgentModelRouting(effectiveModelId, null, "parent", requestedEffort, shapedReasoningEffort);
    }

    /// <summary>
    /// UTF-8 size of the names and descriptions of the parent tools a child inherited — what the
    /// child's every request re-sends, and therefore the per-spawn tool surface a fix would shrink.
    /// Parameter schemas are excluded: they are provider-serialized in shapes this layer does not own,
    /// so including them would make the number depend on the transport rather than on the catalog.
    /// </summary>
    private int MeasureToolCatalogBytes(IReadOnlyCollection<string> inheritedToolNames)
    {
        var inherited = new HashSet<string>(inheritedToolNames, StringComparer.Ordinal);
        var bytes = 0;
        foreach (var contract in _parentContracts)
        {
            if (!inherited.Contains(contract.Name))
            {
                continue;
            }

            bytes += Encoding.UTF8.GetByteCount(contract.Name) + Encoding.UTF8.GetByteCount(contract.Description ?? "");
        }

        return bytes;
    }

    /// <summary>
    /// Creates a MultiTurnAgentLoop configured for a sub-agent with filtered tools.
    /// </summary>
    private async Task<(
        IMultiTurnAgent Agent,
        IConversationStore? Store,
        IStreamingAgent? OwnedProviderAgent,
        SpawnCapabilityRecord Capability,
        SubAgentModelRouting Routing
    )> CreateSubAgentAsync(
        string agentId,
        SubAgentTemplate template,
        string? modelOverride,
        string[]? addTools,
        string[]? removeTools,
        int? modelIntelligence,
        string? modelSelectionSource,
        AgentLineage lineage,
        string? task = null,
        string? spawnName = null,
        bool reconstructed = false
    )
    {
        // Guard the free-form `model` override before anything downstream consumes it. The Agent tool
        // exposes `model` as an unconstrained string, so a parent/controller LLM can fill it with an
        // invented id (e.g. "gpt-5", "o3-mini"), a value that belongs in another field ("general-purpose"
        // is a subagent_type; "none" is a placeholder), or a plain typo. Passed straight through, such a
        // value becomes the request model and hard-fails at the provider with a BadRequest — a wasted
        // spawn plus its tokens and a retry storm. When the host supplied a validator and the override
        // does not validate, DROP it (log once) and fall through to tier/parent resolution exactly as if
        // no override had been given. With no validator (the default) the override passes through
        // unchanged, so every non-host consumer keeps the previous behavior.
        var unknownModel = UnknownModelOverride(modelOverride);
        if (unknownModel is not null)
        {
            _logger.LogWarning(
                "Sub-agent {AgentId} requested unknown model override {ModelOverride}; ignoring it and "
                    + "falling back to the tier/parent model",
                agentId,
                modelOverride
            );
            modelOverride = null;
        }

        // A calling LLM commonly re-states its OWN (parent) model id as the explicit `model` argument
        // while ALSO supplying `modelIntelligence` for a tier it actually wants honored — the model id is
        // the one thing the LLM already knows about itself, so it fills the field rather than leaving it
        // blank. A resolvable spawn tier already beats the model (below); this also covers a tier that
        // resolves nothing, where the redundant self-reference would otherwise override any template
        // tier/model choice, which is exactly how every high-judgment template ended up running on the
        // primary agent's own (mechanical-tier) model. Only clear the override when a tier was ALSO requested:
        // that is the signal the model id is redundant filler rather than a deliberate "run this one on
        // my own model" choice, which a same-as-parent override with no tier still expresses and this
        // must not disturb. Comparison is case-insensitive, matching the tolerant handling already used
        // for template-name resolution (see TryResolveTemplateName).
        if (
            !string.IsNullOrWhiteSpace(modelOverride)
            && modelIntelligence is not null
            && !string.IsNullOrWhiteSpace(_parentModelId)
            && string.Equals(modelOverride, _parentModelId, StringComparison.OrdinalIgnoreCase)
        )
        {
            _logger.LogDebug(
                "Sub-agent {AgentId} requested model override {ModelOverride} equal to the parent's own "
                    + "model alongside tier {ModelIntelligence}; treating the override as a redundant "
                    + "self-reference and resolving via spawn-tier/template instead",
                agentId,
                modelOverride,
                modelIntelligence
            );
            modelOverride = null;
        }

        // A per-spawn model-intelligence tier is the PRIMARY routing mechanism: when the host supplied a tier
        // resolver and the tier resolves to a concrete model, that model runs and any explicit `model` is
        // dropped. A calling LLM names models it guessed or copied; the tier is the operator-sanctioned
        // ladder, so it wins. The resolved id is then fed into option resolution as if it were the requested
        // model, so model + budget inheritance treats it like any pinned model (tier > override > template >
        // parent). A null return (no resolver, unmapped tier, or no routable candidate) leaves the explicit
        // model in charge, or with none the parent-inherited model, exactly as if no tier had been requested.
        var tierSelection =
            modelIntelligence is { } tier && _options.TierModelResolver is { } tierResolver ? tierResolver(tier) : null;
        var tierResolvedModel =
            tierSelection is { } selection && !string.IsNullOrWhiteSpace(selection.ModelId) ? selection.ModelId : null;
        if (tierResolvedModel is not null && !string.IsNullOrWhiteSpace(modelOverride))
        {
            _logger.LogDebug(
                "Sub-agent {AgentId} requested model {ModelOverride} alongside tier {ModelIntelligence}; the "
                    + "tier resolved to {TierModel}, which wins, so the requested model is ignored",
                agentId,
                modelOverride,
                modelIntelligence,
                tierResolvedModel
            );
            modelOverride = null;
        }

        // The operator's conversation-wide default applies only when THIS SPAWN named neither a model nor a
        // resolvable tier. Folding it into effectiveModel is what places it above the template: everything
        // downstream (ResolveSubAgentOptions' model inheritance, the plain path's transport-correct provider
        // choice) already treats effectiveModel as "the model chosen for this spawn", so the ordering
        // spawn-tier > spawn-model > conversation-default > template > parent falls out of one assignment
        // rather than a second, separately-maintained ladder.
        var conversationDefaultModel =
            string.IsNullOrWhiteSpace(modelOverride)
            && tierResolvedModel is null
            && !string.IsNullOrWhiteSpace(_options.DefaultSubAgentModelId)
                ? _options.DefaultSubAgentModelId
                : null;
        var effectiveModel = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride
            : tierResolvedModel ?? conversationDefaultModel;
        var isModelTierResolved = template.IsModelTierResolved || tierResolvedModel is not null;
        // The tier effort belongs to the model its tier picked, so it applies only while that model runs:
        // a spawn tier's model always runs; a tier-authored template's model runs only when this spawn chose
        // no model of its own (override, spawn tier, or conversation default).
        var tierEffort =
            tierResolvedModel is not null ? tierSelection?.Effort
            : template.IsModelTierResolved && effectiveModel is null ? template.TierEffort
            : null;
        // A template-authored effort remains the most specific choice. Next comes the tier's effort, raised
        // to the conversation floor when the floor is higher. The floor is orthogonal to model routing and
        // therefore survives spawn/template model and tier selection; the characteristics factory
        // capability-shapes whichever effort wins for whichever model won. Only when none exists do we
        // apply the older parent-inheritance rule, which is intentionally suppressed by a task-specific
        // model choice (see SubAgentOptions.InheritedEffort).
        var requestedReasoningEffort =
            template.Effort
            ?? AtLeast(tierEffort, _options.ConversationEffortFloor)
            ?? (
                !string.IsNullOrWhiteSpace(modelOverride) || template.IsModelExplicitlySelected || isModelTierResolved
                    ? null
                    : _options.InheritedEffort
            );

        if (TestAgentFactoryOverride != null)
        {
            return (
                TestAgentFactoryOverride(agentId, template),
                TestConversationStoreOverride?.Invoke(agentId, template),
                TestOwnedProviderOverride?.Invoke(agentId, template),
                // A substituted agent has no registered handlers to read, so the receipt reports the
                // PROJECTED toolset and says so rather than claiming a surface that was never built.
                ProjectSpawnCapability(template, addTools, removeTools, model: null) with
                {
                    UnknownModel = unknownModel,
                },
                BuildRouting(
                    template,
                    modelOverride,
                    modelIntelligence,
                    tierResolvedModel,
                    ResolveSubAgentOptions(
                        template.DefaultOptions,
                        effectiveModel,
                        _parentModelId,
                        _parentMaxToken,
                        ParentPromptCaching
                    )?.ModelId,
                    requestedReasoningEffort,
                    modelSelectionSource: modelSelectionSource
                )
            );
        }

        // Resolve the sub-agent's options with model + budget + caching inheritance (tier > override > template > parent).
        var defaultOptions = ResolveSubAgentOptions(
            template.DefaultOptions,
            effectiveModel,
            _parentModelId,
            _parentMaxToken,
            ParentPromptCaching
        );
        // Validate the tool-set request BEFORE anything with a side effect: the owned provider below is
        // allocated for disposal, and AgentThreadOwnership.InheritAsync is a durable write that creates
        // the child's thread directory. BuildEnabledToolSet is a pure function of its inputs and throws
        // for a remove_tools-only request with no base set — when that throw happened after the
        // metadata stamp, the failure path had no store to delete and every rejected spawn left a
        // metadata.json-only ghost conversation behind (#691). The mode-level required tools (#623)
        // are unioned in here AFTER the template filter and the per-spawn overrides; the
        // parent-contract intersection further down is what stops the union from granting a tool the
        // mode itself does not expose.
        //
        // The roster an add_tools "*" expands to (#635): every name the parent exposes. Passed rather
        // than looked up inside so BuildEnabledToolSet stays a pure function of its inputs, and taken
        // from the manager-lifetime field (#675) because the remove_tools diagnostic (#638) re-runs the
        // same builder with the removals omitted and must be handed the IDENTICAL roster, or the two
        // resolutions could disagree about what "before removal" contained.
        var enabledSet = BuildEnabledToolSet(
            template.EnabledTools,
            addTools,
            removeTools,
            _options.RequiredToolNames,
            _parentToolNames,
            _options.CompanionToolNames
        );

        IStreamingAgent providerAgent;
        IStreamingAgent? ownedProviderAgent = null;
        IConversationStore? store = null;
        string? shapedReasoningEffort = null;

        try
        {
            if (template.CharacteristicsAgentFactory is { } characteristicsFactory)
            {
                var modelId = string.IsNullOrWhiteSpace(defaultOptions?.ModelId) ? null : defaultOptions.ModelId;
                // The conversation default counts as an explicit selection HERE and only here: the
                // characteristics factory hands back the parent agent unchanged unless one of these two
                // flags is set, so without it the operator's configured model would be resolved, threaded
                // all the way down, and then silently dropped in favour of the parent's — inert again, one
                // layer deeper and harder to see.
                var modelExplicitlySelected =
                    !string.IsNullOrWhiteSpace(modelOverride)
                    || conversationDefaultModel is not null
                    || template.IsModelExplicitlySelected;
                // A per-spawn tier that resolved to a concrete model counts as a tier-resolved model for
                // this spawn (in addition to a template that was itself tier-authored), so the
                // characteristics gate builds a real provider for it rather than handing back the parent.
                var provider = characteristicsFactory(
                    new SubAgentCharacteristics(modelId, requestedReasoningEffort)
                    {
                        IsModelExplicitlySelected = modelExplicitlySelected,
                        IsModelTierResolved = isModelTierResolved,
                    }
                );
                providerAgent = provider.Agent;
                ownedProviderAgent = provider.OwnsAgent ? provider.Agent : null;
                shapedReasoningEffort = provider.ShapedEffort;

                if (provider.UseParentModel && defaultOptions is not null)
                {
                    defaultOptions = defaultOptions with { ModelId = _parentModelId ?? string.Empty };
                }

                if (provider.ExtraProperties.Count > 0)
                {
                    var requestExtraProperties =
                        defaultOptions?.ExtraProperties ?? ImmutableDictionary<string, object?>.Empty;
                    defaultOptions = (defaultOptions ?? new GenerateReplyOptions()) with
                    {
                        // Template/request values intentionally win over generated reasoning metadata.
                        ExtraProperties = provider.ExtraProperties.SetItems(requestExtraProperties),
                    };
                }
            }
            else
            {
                // A concrete model chosen for this spawn — either a validated `model` override or a
                // per-spawn tier that resolved to a model — needs a provider whose TRANSPORT matches that
                // model. The plain template.AgentFactory() builds the parent/controller's transport, which
                // may differ from the chosen model's (e.g. an Anthropic-transport controller resolving a
                // Responses-transport model, or a Responses-transport controller handed an Anthropic-model
                // override), so it would POST the request to the wrong endpoint and hard-fail with a provider
                // BadRequest (unsupported_api_for_model) plus a retry storm. When the host supplied a tier
                // agent factory, build the transport-correct provider for the effective model and own it for
                // disposal; otherwise fall back to the template's provider (same-transport choices and every
                // parent-model-reuse spawn are unaffected).
                // A copied workflow-controller template may already carry a model resolved from its own
                // frontmatter tier. CharacteristicsAgentFactory is intentionally removed when rebinding that
                // template to the controller, so use the preserved DefaultOptions model as the plain-path
                // provider choice when no per-spawn override/tier supersedes it.
                var plainProviderModel =
                    !string.IsNullOrWhiteSpace(effectiveModel) ? effectiveModel
                    : (template.IsModelExplicitlySelected || template.IsModelTierResolved)
                    && !string.IsNullOrWhiteSpace(defaultOptions?.ModelId)
                        ? defaultOptions.ModelId
                    : null;
                if (_options.PlainPathCharacteristicsAgentFactory is { } plainCharacteristicsFactory)
                {
                    var provider = plainCharacteristicsFactory(
                        new SubAgentCharacteristics(defaultOptions?.ModelId, requestedReasoningEffort)
                        {
                            IsModelExplicitlySelected =
                                !string.IsNullOrWhiteSpace(modelOverride)
                                || conversationDefaultModel is not null
                                || template.IsModelExplicitlySelected,
                            IsModelTierResolved = isModelTierResolved,
                        }
                    );
                    providerAgent = provider.Agent;
                    ownedProviderAgent = provider.OwnsAgent ? provider.Agent : null;
                    shapedReasoningEffort = provider.ShapedEffort;

                    if (provider.UseParentModel && defaultOptions is not null)
                    {
                        defaultOptions = defaultOptions with { ModelId = _parentModelId ?? string.Empty };
                    }

                    if (provider.ExtraProperties.Count > 0)
                    {
                        var requestExtraProperties =
                            defaultOptions?.ExtraProperties ?? ImmutableDictionary<string, object?>.Empty;
                        defaultOptions = (defaultOptions ?? new GenerateReplyOptions()) with
                        {
                            ExtraProperties = provider.ExtraProperties.SetItems(requestExtraProperties),
                        };
                    }
                }
                else
                {
                    if (
                        !string.IsNullOrWhiteSpace(plainProviderModel)
                        && _options.TierAgentFactory is { } tierAgentFactory
                    )
                    {
                        providerAgent = tierAgentFactory(plainProviderModel);
                        ownedProviderAgent = providerAgent;
                    }
                    else
                    {
                        providerAgent = template.AgentFactory();
                    }

                    // Legacy plain-path hosts can still seed pre-shaped reasoning for a delegate that reuses
                    // its parent's model. A selected model may use a different transport, so this fallback is
                    // intentionally skipped there; hosts that need per-model shaping use the characteristics
                    // factory above.
                    if (
                        _options.InheritedReasoning is { Count: > 0 } inheritedReasoning
                        && string.IsNullOrWhiteSpace(plainProviderModel)
                        && (defaultOptions is null || defaultOptions.ExtraProperties.Count == 0)
                    )
                    {
                        defaultOptions = (defaultOptions ?? new GenerateReplyOptions()) with
                        {
                            ExtraProperties = inheritedReasoning,
                        };
                    }
                }
            }

            // Phase clock for the opt-in measurement sink (#670). Started unconditionally - a Stopwatch
            // timestamp is a few nanoseconds and branching here would fork the hot path for no
            // measurable gain - but only READ when a sink exists.
            var spawnClock = Stopwatch.StartNew();

            // Determine conversation store (see ResolveChildStore): a template's own factory wins;
            // otherwise the provenance-aware host factory (#275) is preferred, invoked with THIS manager's
            // own identity so a grandchild is attributed to its actual parent instead of a captured root.
            store = ResolveChildStore(agentId, template, lineage);

            // Stamp the child with the launching conversation's tenant and owner BEFORE the loop
            // runs (#385). A sub-agent thread is minted here, never through the provisioning route,
            // so nothing else ever gives it a tenant - and an untenanted row is indistinguishable
            // from a missing one once Identity:Enforce is on.
            await AgentThreadOwnership
                .InheritAsync(store, lineage.ParentThreadId, ChildThreadId(agentId), CancellationToken.None)
                .ConfigureAwait(false);
            var contextFanOutMs = spawnClock.ElapsedMilliseconds;

            // Build a fresh FunctionRegistry with filtered parent tools. `enabledSet` was resolved (and
            // validated) above, before the provider was allocated and before the metadata stamp, so a
            // rejected request never reaches this point (#691).
            var registry = new FunctionRegistry();
            var inheritedToolNames = new List<string>();

            foreach (var contract in _parentContracts)
            {
                if (!InheritsParentTool(contract.Name, enabledSet, out var handler))
                {
                    continue;
                }

                // The host may hand this child its own version of the tool; only a tool that passed the
                // filter above is ever offered, so an override can replace an inherited tool, never add one.
                var own = await OverrideInheritedToolAsync(agentId, contract, handler).ConfigureAwait(false);
                _ = own is not null
                    ? registry.AddProvider(own)
                    : registry.AddFunction(contract, handler, "ParentTools");
                inheritedToolNames.Add(contract.Name);
            }

            _options.Instrumentation?.RecordSpawn(
                new SubAgentSpawnTiming
                {
                    AgentId = agentId,
                    Template = template.Name ?? string.Empty,
                    ToolRegistryMs = spawnClock.ElapsedMilliseconds - contextFanOutMs,
                    ContextFanOutMs = contextFanOutMs,
                    TotalMs = spawnClock.ElapsedMilliseconds,
                    InheritedToolCount = inheritedToolNames.Count,
                    // The size question, not the duration question: timings move with the hardware and
                    // a fast box hides a catalog that keeps growing, so this is the number a threshold
                    // can be set on. Computed only when a sink exists, since it walks every contract.
                    ToolCatalogBytes = MeasureToolCatalogBytes(inheritedToolNames),
                    Reconstructed = reconstructed,
                }
            );

            // Observability: the effective tool set this sub-agent inherited from its parent. Tool names
            // are content-free system identifiers (no task/prompt/EUII), and this is the boundary that
            // answers "did the delegate actually receive the tools?" — key for workflow transparency.
            _logger.LogDebug(
                "Sub-agent {AgentId} (template {Template}) inherited {InheritedToolCount} parent tool(s): {InheritedToolNames}",
                agentId,
                template.Name,
                inheritedToolNames.Count,
                inheritedToolNames
            );

            // The #623 warning floor, at the same boundary as the inherited-toolset line above so
            // "ordered to work the board" and "received no board tools" are correlated in one place.
            WarnIfBoardDispatchLacksTaskTools(agentId, template, spawnName, task, inheritedToolNames);

            // Under collaboration the child ALWAYS gets its own manager, because messaging is not
            // delegation. SubAgentToolProvider already withholds the spawn tools when the child has no
            // delegation budget while still offering GetAgents/SendMessage — but that distinction was
            // unreachable while a depth-limited child was handed no options at all, since the loop only
            // builds the tool provider when it has them. The effect was a leaf registered in the
            // directory with an inbox and a write endpoint, addressable by anyone, and unable to answer:
            // with the default MaxDelegationDepth of 1 that silenced EVERY sub-agent. Handing the child
            // subAgentOptions gives it an independent SubAgentManager (own concurrency pool, own queue)
            // while the shared bundle keeps capacity and depth root-wide, and AdmitAgent still
            // refuses an over-depth spawn defensively. Without collaboration this stays null — the
            // historical recursion guard, where exactly one level of ordinary sub-agents exists.
            var childCollaboration = GetChildCollaboration(agentId);
            var childParticipatesInCollaboration = childCollaboration is not null;

            // Tools that must be built per agent because they act AS that agent (the #244 transcript read
            // is the case in hand) cannot be inherited, so the host supplies a factory and the child gets
            // its OWN instance here — before the loop below snapshots what its own sub-agents inherit, so
            // the child advertises the tool while the grandchild is handed the same factory rather than
            // this instance. Only collaborating children have an agent id to be bound to.
            if (
                childCollaboration is { } childAgent
                && _options.ChildToolProviderFactory?.Invoke(childAgent.AgentId) is { } childToolProvider
            )
            {
                _ = registry.AddProvider(childToolProvider);
            }

            var childLoop = new MultiTurnAgentLoop(
                providerAgent,
                registry,
                threadId: ChildThreadId(agentId),
                // Explicit tool-control overload: a child gets both browser-hosted client tools unless
                // the host opted them out (unattended or headless runs), but this overload is used
                // regardless because the back-compat one has no descendantQuestionSink parameter — the
                // child's questions must route to this manager's sink rather than the child's own
                // persist-and-publish path.
                includeAskUserQuestionTool: _options.IncludeAskUserQuestionTool,
                includeNotifyClientTool: _options.IncludeNotifyClientTool,
                systemPrompt: template.SystemPrompt,
                defaultOptions: defaultOptions,
                maxTurnsPerRun: template.MaxTurnsPerRun,
                outputChannelCapacity: _options.OutputChannelCapacity,
                store: store,
                logger: _logger is NullLogger ? null : new SubAgentLoopLoggerAdapter(_logger),
                // Not _options: a child runs its own delegations, so it must not inherit the spawn
                // authority this level's host holds over ITS spawns (see ForChildLoop).
                subAgentOptions: childParticipatesInCollaboration ? ChildOptions : null,
                subAgentTemplateSource: childParticipatesInCollaboration ? _source : null,
                lifecycleServices: MultiTurnLifecycleServices.ForSpawnedAgent(_lifecycleServices, lineage),
                collaboration: childCollaboration,
                descendantQuestionSink: _descendantQuestionSink,
                compaction: ChildOptions.Compaction
            )
            {
                // The child's own name, filled in only when the notice carries none — so a
                // GRANDCHILD's name, already stamped one level down, survives this hop. Set here
                // rather than as a constructor argument to keep the published constructor's CLR
                // signature intact for already-compiled package consumers.
                PendingQuestionObserver = PendingQuestionObserver is null
                    ? null
                    : new ScopedPendingQuestionObserver(PendingQuestionObserver, agentName: spawnName ?? template.Name),
                // A child works in its parent's sandbox, so its large output is saved to the same place.
                ToolOutputSpill = (_parentAgent as MultiTurnAgentBase)?.ToolOutputSpill,
            };

            // #635/#638/#644: an add_tools entry that matched no parent tool, a remove_tools entry that
            // withheld nothing or that the child holds anyway, or a filter that resolved the whole
            // toolset away, must not pass quietly regardless of what the dispatch prompt said. Resolved
            // AFTER the loop because its registered handlers are the child's truthful capability
            // surface; the same record backs the warnings below and the spawn receipt (#671).
            var capability = BuildSpawnCapabilityRecord(
                template,
                addTools,
                removeTools,
                enabledSet,
                inheritedToolNames,
                childLoop.RegisteredToolNames
            ) with
            {
                UnknownModel = unknownModel,
            };

            WarnAboutSpawnCapability(agentId, template, capability);

            return (
                childLoop,
                store,
                ownedProviderAgent,
                capability,
                // Capture the FINAL resolved model and the winning selection input together. This is the
                // authoritative presentation record; callers must not reconstruct routing from the LLM's raw
                // Agent arguments because workflow authority may have replaced placeholder values.
                BuildRouting(
                    template,
                    modelOverride,
                    modelIntelligence,
                    tierResolvedModel,
                    defaultOptions?.ModelId,
                    requestedReasoningEffort,
                    shapedReasoningEffort,
                    modelSelectionSource
                )
            );
        }
        catch
        {
            // Roll back partial construction. Attempt each cleanup INDEPENDENTLY so a failure in one
            // (e.g. store disposal throwing) does not skip the other (provider disposal), and let the
            // ORIGINAL construction exception propagate — cleanup failures are logged, never rethrown,
            // so they can't mask the real cause.
            if (store is IAsyncDisposable disposableStore)
            {
                try
                {
                    await disposableStore.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Store dispose failed while rolling back sub-agent {AgentId} construction",
                        agentId
                    );
                }
            }

            try
            {
                await DisposeProviderAgentAsync(ownedProviderAgent);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Provider dispose failed while rolling back sub-agent {AgentId} construction",
                    agentId
                );
            }

            throw;
        }
    }

    /// <summary>
    /// Disposes a provider agent regardless of whether it exposes async or synchronous disposal.
    /// No-op when <paramref name="provider"/> is null or implements neither disposal interface.
    /// </summary>
    private static async ValueTask DisposeProviderAgentAsync(IStreamingAgent? provider)
    {
        if (provider is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
        else if (provider is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    // The higher of two efforts, either of which may be absent. ReasoningEffort is declared weakest-first,
    // so comparing its values orders it; this is a request-side choice, not a provider rank.
    private static ReasoningEffort? AtLeast(ReasoningEffort? effort, ReasoningEffort? floor) =>
        effort is { } e && floor is { } f ? (e >= f ? e : f) : effort ?? floor;

    /// <summary>
    /// Resolves the sub-agent's <see cref="GenerateReplyOptions"/> with model inheritance: an explicit
    /// per-spawn <paramref name="modelOverride"/> wins, else the template's own
    /// <see cref="GenerateReplyOptions.ModelId"/>, else the PARENT agent's model
    /// (<paramref name="parentModelId"/>). The parent fallback stops a template that sets no model
    /// (e.g. the built-in sub-agents) from letting the provider agent use its hardcoded default model,
    /// which often isn't valid on the parent's backend (observed: a sub-agent sending
    /// <c>claude-3-sonnet-20240229</c> to a backend that only serves the parent's model → HTTP 400
    /// <c>model_not_supported</c>). The per-turn output budget inherits the same way: the template's own
    /// <see cref="GenerateReplyOptions.MaxToken"/> wins, else the parent's effective budget
    /// (<paramref name="parentMaxToken"/>) — so a delegate gets the spawning conversation's headroom
    /// instead of the provider's 4096 default, which truncates a tool-call's argument JSON at
    /// <c>stop_reason=max_tokens</c>. Prompt caching inherits too: a template left at
    /// <see cref="PromptCachingMode.Off"/> (the default, so indistinguishable from "unset") takes the
    /// parent's <paramref name="parentPromptCaching"/> — otherwise a delegate re-bills its whole history
    /// as uncached input on every call. An inherited <see cref="PromptCachingMode.AutoOneHour"/> becomes
    /// <see cref="PromptCachingMode.Auto"/> (5 minutes), because a short-lived delegate would not repay the
    /// 1-hour write premium; a template that sets <see cref="PromptCachingMode.AutoOneHour"/> itself keeps
    /// it. Any other template option fields are preserved. Returns null only
    /// when nothing is available anywhere AND the template carried no options, so the previous
    /// "inherit the provider's own defaults" behavior is unchanged when there is genuinely nothing to set.
    /// </summary>
    internal static GenerateReplyOptions? ResolveSubAgentOptions(
        GenerateReplyOptions? templateDefaults,
        string? modelOverride,
        string? parentModelId,
        int? parentMaxToken = null,
        PromptCachingMode parentPromptCaching = PromptCachingMode.Off
    )
    {
        var templateModel = templateDefaults?.ModelId;
        var model =
            !string.IsNullOrWhiteSpace(modelOverride) ? modelOverride
            : !string.IsNullOrWhiteSpace(templateModel) ? templateModel
            : parentModelId;

        var hasModel = !string.IsNullOrWhiteSpace(model);
        // Only apply an inherited budget when the template didn't set its own — the template always wins.
        var inheritBudget = templateDefaults?.MaxToken is null && parentMaxToken is not null;
        var inheritCaching =
            (templateDefaults?.PromptCaching ?? PromptCachingMode.Off) == PromptCachingMode.Off
            && parentPromptCaching != PromptCachingMode.Off;

        if (!hasModel && !inheritBudget && !inheritCaching)
        {
            // Nothing to set — preserve the exact previous behavior (return the template unchanged, null
            // included) so a genuinely empty resolution still yields the provider's own defaults.
            return templateDefaults;
        }

        var resolved = templateDefaults ?? new GenerateReplyOptions();
        if (hasModel)
        {
            // hasModel == !IsNullOrWhiteSpace(model), so model is non-null here (the compiler can't infer it).
            resolved = resolved with
            {
                ModelId = model!,
            };
        }

        if (inheritBudget)
        {
            resolved = resolved with { MaxToken = parentMaxToken };
        }

        if (inheritCaching)
        {
            // A delegate is short-lived, so the 1-hour write premium would not be repaid: it stays on 5 minutes.
            resolved = resolved with
            {
                PromptCaching =
                    parentPromptCaching == PromptCachingMode.AutoOneHour ? PromptCachingMode.Auto : parentPromptCaching,
            };
        }

        return resolved;
    }

    /// <summary>
    /// Builds the effective set of enabled tool names from template filter + overrides.
    /// Returns null when all tools should be available (no filtering).
    /// </summary>
    /// <remarks>
    /// <paramref name="requiredTools"/> (the mode-level enforcement of #623) is unioned LAST — after
    /// the template filter AND the per-spawn add/remove overrides — so neither a template's
    /// restricted <c>tools:</c> list nor a spawn-time <c>removeTools</c> can strip a tool the mode
    /// requires every sub-agent to carry. When no filtering is in play (null result) the union is a
    /// no-op by construction: every tool is already available. Names that the parent does not expose
    /// are unioned here but never materialize, because the caller intersects the set with the
    /// parent's inheritable contracts — which is what keeps a mode from granting what it lacks.
    /// <para>
    /// <paramref name="addTools"/> matches EXACT tool names, with one exception: the all-tools
    /// wildcard (<c>*</c> or <c>*:*</c>, see <see cref="IsAllToolsWildcard"/>) expands to every name
    /// in <paramref name="inheritableToolNames"/> — "every tool the parent exposes", which is what a
    /// model writing <c>add_tools: "*"</c> means (#635). Before that expansion the token was added to
    /// the set as a literal tool NAME, matched nothing at the intersection below, and so narrowed the
    /// child to the required tools alone — a total capability loss with no error. Expanding rather
    /// than rejecting keeps <c>removeTools</c> composable ("everything except X"), which the
    /// no-base-set throw below otherwise makes unexpressible. Other spellings (<c>all</c>, a
    /// group wildcard like <c>tasks:*</c>) are deliberately NOT wildcards here — <c>all</c> is a
    /// legal tool name and this field has no group language — but a spawn whose add list matches
    /// nothing is now reported by <see cref="BuildSpawnCapabilityRecord"/> rather than
    /// passing quietly (#623's lesson).
    /// </para>
    /// <para>
    /// <paramref name="companionTools"/> (<see cref="SubAgentOptions.CompanionToolNames"/>) apply after the
    /// required-tools union, so a required key brings its companions too. A companion the spawn's
    /// <paramref name="removeTools"/> names stays out: an explicit removal wins over an implied grant. So
    /// does one missing from <paramref name="inheritableToolNames"/> (when given): the parent cannot grant it.
    /// </para>
    /// </remarks>
    internal static HashSet<string>? BuildEnabledToolSet(
        IReadOnlyList<string>? templateEnabledTools,
        string[]? addTools,
        string[]? removeTools,
        IReadOnlyCollection<string>? requiredTools = null,
        IReadOnlyCollection<string>? inheritableToolNames = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? companionTools = null
    )
    {
        if (templateEnabledTools == null && addTools == null && removeTools == null)
        {
            return null; // No filtering
        }

        HashSet<string>? result = null;

        if (templateEnabledTools != null)
        {
            result = [.. templateEnabledTools];
        }

        if (addTools != null)
        {
            result ??= [];
            foreach (var tool in addTools)
            {
                if (IsAllToolsWildcard(tool))
                {
                    // "*" is a request for the parent's whole surface, not for a tool literally
                    // named "*". With no roster to enumerate (a caller that did not supply one, or
                    // a parent exposing nothing) it contributes no names; the wildcard token itself
                    // is never added, so it can never masquerade as a tool name downstream.
                    if (inheritableToolNames is not null)
                    {
                        result.UnionWith(inheritableToolNames);
                    }

                    continue;
                }

                _ = result.Add(tool);
            }
        }

        if (removeTools != null)
        {
            if (result == null)
            {
                // removeTools without a base set: cannot remove from "all tools"
                // since we don't know the full tool list here. Treat as error.
                throw new InvalidOperationException(
                    "Cannot specify removeTools without enabledTools or addTools. "
                        + "Use template EnabledTools to define the base set, then remove from it."
                );
            }

            foreach (var tool in removeTools)
            {
                _ = result.Remove(tool);
            }
        }

        if (requiredTools is { Count: > 0 } && result is not null)
        {
            foreach (var tool in requiredTools)
            {
                _ = result.Add(tool);
            }
        }

        if (companionTools is { Count: > 0 } && result is not null)
        {
            foreach (var (tool, companions) in companionTools)
            {
                if (!result.Contains(tool))
                {
                    continue;
                }

                foreach (var companion in companions)
                {
                    // A companion the parent lacks would never materialize, yet it would still read as part of the
                    // base set, so a remove_tools naming it would stop reporting that it withheld nothing.
                    if (
                        (
                            inheritableToolNames is null
                            || inheritableToolNames.Contains(companion, StringComparer.Ordinal)
                        ) && (removeTools is null || !removeTools.Contains(companion, StringComparer.Ordinal))
                    )
                    {
                        _ = result.Add(companion);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Whether <paramref name="tool"/> is the all-tools wildcard in a spawn's <c>add_tools</c> list:
    /// <c>*</c>, or the fully-qualified <c>*:*</c> that #623's <c>group:tool</c> pattern language
    /// makes a natural second guess. Trimmed, because the list arrives comma-split from a model.
    /// </summary>
    /// <remarks>
    /// Deliberately narrow. <c>all</c> is not a wildcard here: it is a legal tool name, and reading it
    /// as "everything" would silently over-grant. A group wildcard such as <c>tasks:*</c> is not one
    /// either — <c>add_tools</c> has no group language, only exact names — and both are covered
    /// instead by <see cref="BuildSpawnCapabilityRecord"/>, which refuses to let an add
    /// entry that matched nothing pass in silence.
    /// </remarks>
    internal static bool IsAllToolsWildcard(string? tool)
    {
        var trimmed = tool?.Trim();
        return trimmed is "*" or "*:*";
    }

    /// <summary>
    /// The child's own version of one inherited tool from <see cref="SubAgentOptions.InheritedToolOverride"/>, or
    /// null to inherit the parent's function. A host exception is logged and also yields null: a host fault
    /// never fails a spawn. No caller token reaches a spawn, so the host's own timeout is just another failure.
    /// </summary>
    private async ValueTask<IFunctionProvider?> OverrideInheritedToolAsync(
        string agentId,
        FunctionContract contract,
        ToolHandler handler
    )
    {
        if (_options.InheritedToolOverride is not { } inheritedToolOverride)
        {
            return null;
        }

        try
        {
            return await inheritedToolOverride(new InheritedTool(agentId, contract, handler), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Inherited tool override failed for sub-agent {AgentId} tool {ToolName}; it inherits the parent's tool",
                agentId,
                contract.Name
            );
            return null;
        }
    }

    /// <summary>
    /// Whether a child resolved to <paramref name="enabledSet"/> inherits the parent tool
    /// <paramref name="name"/>, and the handler it inherits with it.
    /// </summary>
    /// <remarks>
    /// AskUserQuestion/NotifyClient (#246) are excluded from the ParentTools copy: every
    /// <c>MultiTurnAgentLoop</c> constructor — including a child's — registers its OWN correctly-scoped
    /// instance of each unconditionally. Copying the parent's entry too would leave two registrations
    /// of the same tool name in the child's fresh registry, and <c>FunctionRegistry.Build()</c>'s
    /// default (throwing) conflict resolution would crash that sub-agent's construction.
    /// <para>
    /// Shared with <see cref="ProjectSpawnCapability"/> so a queued spawn's projected toolset and the
    /// toolset the pump later registers are decided by one rule rather than two that can diverge.
    /// </para>
    /// </remarks>
    private bool InheritsParentTool(string name, HashSet<string>? enabledSet, out ToolHandler handler)
    {
        handler = null!;
        return !IsNeverInheritedTool(name)
            && (enabledSet is null || enabledSet.Contains(name))
            && _parentHandlers.TryGetValue(name, out handler!);
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a tool that is STRUCTURALLY never inherited by a sub-agent,
    /// no matter what the template or the spawn asks for: <c>AskUserQuestion</c> and
    /// <c>NotifyClient</c> (#246), which every <see cref="MultiTurnAgentLoop"/> — including the child
    /// built here — registers its own correctly-scoped instance of unconditionally.
    /// </summary>
    /// <remarks>
    /// Used by the parent-contract intersection to skip them, and by
    /// <see cref="BuildSpawnCapabilityRecord"/> to count only what could actually have been
    /// inherited. Counting them was wrong twice over (#638): the empty-toolset warning reported a
    /// parent tool count larger than the number of tools any child could ever receive, and on a parent
    /// exposing ONLY these two it fired on a spawn whose empty toolset was structurally unavoidable.
    /// </remarks>
    internal static bool IsNeverInheritedTool(string name) =>
        name is AskUserQuestionToolProvider.ToolName or NotifyClientToolProvider.ToolName;

    /// <summary>
    /// Case-insensitive markers whose presence in a spawn's dispatch prompt is read as "this agent
    /// was ordered to work the todo board" for the #623 warning floor. Deliberately a simple,
    /// documented substring heuristic (per the WI): the distinctive task-tool names a dispatch
    /// order typically cites, plus the common phrasings for the board itself. False negatives cost
    /// only a missing warning; false positives cost only a spurious one-line warning.
    /// </summary>
    internal static readonly string[] TodoBoardPromptMarkers =
    [
        "claim-task",
        "assign-task",
        "update-task",
        "list-tasks",
        "bulk-initialize",
        // Spaced variants: the #623 incident's literal dispatch line was "Claim Todo 2.1 under
        // name correctness-reviewer" — no hyphenated tool name, no board phrase — so the marker
        // heuristic must catch the plain-English imperative too, not only tool-name citations.
        "claim task",
        "claim todo",
        "todo board",
        "task board",
        "todo list",
        "task id",
    ];

    /// <summary>
    /// Whether <paramref name="task"/> (a spawn's dispatch prompt) references the todo board per
    /// <see cref="TodoBoardPromptMarkers"/>.
    /// </summary>
    internal static bool ReferencesTodoBoard(string? task) =>
        !string.IsNullOrEmpty(task)
        && TodoBoardPromptMarkers.Any(marker => task.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The #623 warning floor: a spawn whose dispatch prompt orders board work (or whose name has a
    /// board task assigned to it, per the host's <see cref="SubAgentOptions.TaskAssignmentProbe"/>)
    /// but whose RESOLVED toolset carries none of the host-declared task tools gets a Warning naming
    /// the template — the silent failure of #623, where 4 of 8 reviewers were ordered to claim tasks
    /// their restricted templates had stripped the tools for (and one fabricated compliance). Logged
    /// regardless of whether the mode opted into <see cref="SubAgentOptions.RequiredToolNames"/>;
    /// inert unless the host supplies <see cref="SubAgentOptions.TaskToolNames"/>.
    /// </summary>
    private void WarnIfBoardDispatchLacksTaskTools(
        string agentId,
        SubAgentTemplate template,
        string? spawnName,
        string? task,
        List<string> inheritedToolNames
    )
    {
        if (_options.TaskToolNames is not { Count: > 0 } taskTools)
        {
            return;
        }

        if (inheritedToolNames.Any(name => taskTools.Contains(name)))
        {
            return;
        }

        var referencesBoard =
            ReferencesTodoBoard(task)
            || (spawnName is not null && (_options.TaskAssignmentProbe?.Invoke(spawnName) ?? false));
        if (!referencesBoard)
        {
            return;
        }

        _logger.LogWarning(
            "Sub-agent {AgentId} (template {Template}, name {SpawnName}) was dispatched with todo-board "
                + "work but its resolved toolset contains NONE of the task tools ({TaskToolNames}); the "
                + "template's restricted tool list strips them, so it cannot claim or update any task it "
                + "was ordered to work. Set the mode's sub-agent required tools to guarantee them.",
            agentId,
            template.Name,
            spawnName,
            taskTools
        );
    }

    /// <summary>
    /// The #635 generalization of #623's lesson — <em>a pattern that matches nothing must not pass
    /// quietly</em> — applied to the spawn argument rather than the mode property. Two silent
    /// narrowings are reported here, both independent of what the dispatch prompt said and of
    /// whether the host wired <see cref="SubAgentOptions.TaskToolNames"/>:
    /// <list type="bullet">
    /// <item>an <c>add_tools</c> entry naming a tool the parent does not expose (a typo, an
    /// unsupported group pattern such as <c>tasks:*</c>, or a bare <c>all</c>) — the caller asked
    /// for something and got nothing, with no other signal;</item>
    /// <item>a <c>remove_tools</c> entry that withheld nothing — the #638 F-001 hole, where
    /// <c>add_tools: "*", remove_tools: "tasks:*"</c> OVER-grants: the child receives every board
    /// tool while the caller plainly meant to withhold them, previously with no signal at all;</item>
    /// <item>a <c>remove_tools</c> entry that was removed and then put back by the mode's
    /// <see cref="SubAgentOptions.RequiredToolNames"/> union — deliberate policy (#623), but the same
    /// observable outcome for the caller, so it is reported rather than left to be inferred;</item>
    /// <item>a resolved toolset that inherited NOTHING while the parent had tools to give — the
    /// total capability loss that the literal <c>*</c> used to produce.</item>
    /// </list>
    /// Warning, not an error: a template may legitimately restrict itself down to zero parent tools,
    /// and refusing the spawn would turn a diagnosable line into an outage.
    /// <para>
    /// The empty-toolset line counts and gates on the INHERITABLE contracts only (see
    /// <see cref="IsNeverInheritedTool"/>), and stays silent for a deliberate deny-all template
    /// (<c>tools: []</c>, which <c>SubAgentMarkdownParser.NormalizeTools</c> turns into an
    /// empty-but-not-null list — that is how "deny all" is spelled) when the spawn asked for nothing
    /// either. Both are #638 F-002: a warning that fires on correct configuration trains people to
    /// ignore it, which costs the very signal these warnings exist to add.
    /// </para>
    /// <para>
    /// #671 folded the classification out of the log statements and into this record, which the spawn
    /// RECEIPT also serializes. A warning only helps someone reading the operator log; the dispatching
    /// model never sees one, so the same mismatch that is "diagnosable" for an operator was silent
    /// work debt for the caller. One resolution backing both (#641) is what stops the receipt and the
    /// log line from ever disagreeing about what the sub-agent can do. <c>effectiveToolNames</c> is the
    /// child loop's REGISTERED tool names, or null for a spawn still sitting in the defer queue — which
    /// has no loop yet and therefore reports a projected toolset instead.
    /// </para>
    /// </summary>
    private SpawnCapabilityRecord BuildSpawnCapabilityRecord(
        SubAgentTemplate template,
        string[]? addTools,
        string[]? removeTools,
        HashSet<string>? enabledSet,
        IReadOnlyCollection<string> inheritedToolNames,
        IReadOnlyCollection<string>? effectiveToolNames
    )
    {
        string[] unmatchedAddTools = addTools is { Length: > 0 }
            ? [.. addTools.Where(tool => !IsAllToolsWildcard(tool) && !_parentToolNameSet.Contains(tool))]
            : [];

        var (unremovable, withheldNothing, restored) = ClassifyRemoveTools(
            template,
            addTools,
            removeTools,
            inheritedToolNames,
            effectiveToolNames
        );

        // A template that declares an EMPTY tools list is asking for exactly this outcome. Only when
        // the spawn added nothing on top: `tools: []` plus an add_tools that resolved to nothing IS a
        // collapse, because the caller asked for a tool and did not get it.
        var deliberateDenyAll = template.EnabledTools is { Count: 0 } && addTools is null or { Length: 0 };

        return new SpawnCapabilityRecord(
            // Ordered so two receipts for the same resolution are byte-identical; the registry's key
            // order is unspecified.
            Tools: [.. (effectiveToolNames ?? inheritedToolNames).Order(StringComparer.Ordinal)],
            ToolsSource: effectiveToolNames is null
                ? SpawnCapabilityRecord.ProjectedSource
                : SpawnCapabilityRecord.RegisteredSource,
            UnmatchedAddTools: unmatchedAddTools,
            UnremovableTools: unremovable,
            RemoveToolsWithheldNothing: withheldNothing,
            RestoredByRequiredTools: restored,
            EmptyInheritedToolset: enabledSet is not null
                && inheritedToolNames.Count == 0
                && _inheritableToolCount > 0
                && !deliberateDenyAll
        );
    }

    /// <summary>
    /// The capability a DEFERRED spawn will have once the pump starts it: the same filters resolved
    /// against the parent's surface, with no loop to read a registered toolset from yet.
    /// </summary>
    /// <remarks>
    /// A queued receipt has to be honest about both halves. Omitting the toolset would read as "this
    /// delegate has no tools" and send the dispatcher looking elsewhere; claiming a registered one
    /// would name handlers that do not exist. It projects, says so via
    /// <see cref="SpawnCapabilityRecord.ProjectedSource"/>, and still reports every mismatch that is
    /// already decidable from the arguments — those do not become truer once a slot frees.
    /// </remarks>
    private SpawnCapabilityRecord ProjectSpawnCapability(
        SubAgentTemplate template,
        string[]? addTools,
        string[]? removeTools,
        string? model
    )
    {
        var enabledSet = BuildEnabledToolSet(
            template.EnabledTools,
            addTools,
            removeTools,
            _options.RequiredToolNames,
            _parentToolNames,
            _options.CompanionToolNames
        );

        string[] projected = [.. _parentToolNames.Where(name => InheritsParentTool(name, enabledSet, out _))];

        return BuildSpawnCapabilityRecord(
            template,
            addTools,
            removeTools,
            enabledSet,
            projected,
            effectiveToolNames: null
        ) with
        {
            UnknownModel = UnknownModelOverride(model),
        };
    }

    /// <summary>
    /// The <paramref name="model"/> override itself when the host's validator rejects it, else null.
    /// One check shared by spawn-time routing and the queued receipt, so both name the same id.
    /// </summary>
    private string? UnknownModelOverride(string? model) =>
        !string.IsNullOrWhiteSpace(model) && _options.ModelOverrideValidator is { } isKnownModel && !isKnownModel(model)
            ? model
            : null;

    /// <summary>
    /// Emits the operator log lines for a resolved <see cref="SpawnCapabilityRecord"/>. Purely a
    /// rendering of the record — it classifies nothing itself, so the log and the receipt cannot drift.
    /// </summary>
    private void WarnAboutSpawnCapability(string agentId, SubAgentTemplate template, SpawnCapabilityRecord capability)
    {
        if (capability.UnmatchedAddTools.Count > 0)
        {
            _logger.LogWarning(
                "Sub-agent {AgentId} (template {Template}) was spawned with add_tools naming "
                    + "{UnmatchedCount} tool(s) the parent does not expose ({UnmatchedToolNames}); they were "
                    + "ignored. "
                    + SpawnCapabilityCodes.AddToolsGrammar,
                agentId,
                template.Name,
                capability.UnmatchedAddTools.Count,
                capability.UnmatchedAddTools
            );
        }

        if (capability.RemoveToolsWithheldNothing.Count > 0)
        {
            _logger.LogWarning(
                "Sub-agent {AgentId} (template {Template}) was spawned with remove_tools naming "
                    + "{UnmatchedCount} tool(s) that were not in its toolset to begin with "
                    + "({UnmatchedToolNames}); nothing was withheld. "
                    + SpawnCapabilityCodes.RemoveToolsGrammar,
                agentId,
                template.Name,
                capability.RemoveToolsWithheldNothing.Count,
                capability.RemoveToolsWithheldNothing
            );
        }

        if (capability.UnremovableTools.Count > 0)
        {
            _logger.LogWarning(
                "Sub-agent {AgentId} (template {Template}) was spawned with remove_tools naming "
                    + "{UnremovableCount} tool(s) it is given directly rather than inheriting "
                    + "({UnremovableToolNames}); remove_tools narrows only the INHERITED set, so the "
                    + "sub-agent still has them.",
                agentId,
                template.Name,
                capability.UnremovableTools.Count,
                capability.UnremovableTools
            );
        }

        if (capability.RestoredByRequiredTools.Count > 0)
        {
            _logger.LogWarning(
                "Sub-agent {AgentId} (template {Template}) was spawned with remove_tools naming "
                    + "{RestoredCount} tool(s) this mode requires every sub-agent to carry "
                    + "({RestoredToolNames}); they were removed and then restored by the required-tools "
                    + "union, so the sub-agent still has them.",
                agentId,
                template.Name,
                capability.RestoredByRequiredTools.Count,
                capability.RestoredByRequiredTools
            );
        }

        if (capability.EmptyInheritedToolset)
        {
            _logger.LogWarning(
                "Sub-agent {AgentId} (template {Template}) resolved to an EMPTY inherited toolset from a "
                    + "parent exposing {InheritableToolCount} inheritable tool(s); the template's tools list and "
                    + "the spawn's add_tools/remove_tools together matched none of them, so this sub-agent can "
                    + "call no inherited tool at all.",
                agentId,
                template.Name,
                _inheritableToolCount
            );
        }
    }

    /// <summary>
    /// The <c>remove_tools</c> half of #638 F-001. <c>remove_tools</c> matches EXACT tool names and
    /// has no wildcard or group language at all, so <c>remove_tools: "tasks:*"</c> — or the literal
    /// <c>"*"</c> — removes a tool by that name, finds none, and withholds nothing. Paired with the
    /// <c>add_tools: "*"</c> that #636 taught, that is a silent OVER-grant: the caller wrote
    /// "everything except the board tools" and the child got the board tools.
    /// <para>
    /// Deliberately a diagnostic rather than new wildcard language on this side, because there is no
    /// safe automatic interpretation of an entry like <c>tasks:*</c>. Reading it as a group pattern
    /// silently UNDER-grants for a caller who genuinely has a tool named <c>tasks:*</c>; failing
    /// closed on an unmatched entry turns a model typo into a dead sub-agent on a field the model
    /// authors on every spawn. Between guessing wrong quietly, refusing loudly, and doing the literal
    /// thing and saying so, the third is the only one whose failure mode is recoverable. Group
    /// patterns would also have to mean something <c>add_tools</c> does not mean (#636), which is the
    /// same asymmetry that made this reachable. The warning covers the whole class — typos,
    /// <c>all</c>, group patterns, and names simply not in the base set — where a wildcard would
    /// only cover the spellings we happened to think of.
    /// </para>
    /// <para>
    /// The classification REPORTS the over-grant; it does not prevent it. The half of #638 with a
    /// path to preventing the mistake is the <c>remove_tools</c> schema description in
    /// <c>SubAgentToolProvider</c>, which the model reads on every spawn.
    /// </para>
    /// </summary>
    /// <returns>
    /// The three mutually exclusive outcomes, so each <c>remove_tools</c> entry appears in at most
    /// one of them (an entry that was in the base set and is now gone did its job and appears in none).
    /// </returns>
    private (string[] Unremovable, string[] WithheldNothing, string[] RestoredByRequiredTools) ClassifyRemoveTools(
        SubAgentTemplate template,
        string[]? addTools,
        string[]? removeTools,
        IReadOnlyCollection<string> inheritedToolNames,
        IReadOnlyCollection<string>? effectiveToolNames
    )
    {
        if (removeTools is not { Length: > 0 })
        {
            return ([], [], []);
        }

        // The set the removals actually operated on: the SAME production builder, re-run with the
        // removals (and the required-tools union) omitted, so the diagnostic cannot drift from the
        // resolution it describes. Null only on the path where BuildEnabledToolSet already threw for
        // removeTools without a base set, which never reaches here.
        var beforeRemoval = BuildEnabledToolSet(
            template.EnabledTools,
            addTools,
            removeTools: null,
            requiredTools: null,
            _parentToolNames,
            _options.CompanionToolNames
        );

        if (beforeRemoval is null)
        {
            return ([], [], []);
        }

        // #641 F-001: classify against the MATERIALIZED toolset, never the resolved NAME set. The
        // resolved set is only a name filter; the child's real surface is that filter intersected
        // with the parent's contracts and handlers, minus IsNeverInheritedTool - which is exactly
        // what inheritedToolNames already holds, computed by the caller from the very loop that
        // registered the tools. A required name the parent cannot materialize survives into the
        // resolved set and is still absent from the child, so reading the name set reports it as
        // restored when it is not, and - the partition being exclusive - suppresses the accurate
        // line at the same time.
        var childToolset = new HashSet<string>(inheritedToolNames, StringComparer.Ordinal);

        // #644: a tool the child DEMONSTRABLY holds that the parent never exposed did not come through
        // inheritance at all - it came from the per-agent ChildToolProviderFactory or from the child
        // loop's own registrations. remove_tools narrows only the inherited set, so it could never
        // have withheld it. Naming that entry "withheld nothing" is false in the direction that costs
        // work: the dispatcher concludes the delegate LACKS a capability it has. Generic set
        // membership, so it holds for any host tool. A queued spawn has no registered surface yet and
        // therefore cannot claim this either way - it reports none.
        string[] unremovable = effectiveToolNames is null
            ? []
            : [.. removeTools.Where(tool => effectiveToolNames.Contains(tool) && !_parentToolNameSet.Contains(tool))];

        // Removed, then restored by the mode's required-tools union (#623) AND actually materialized
        // in the child. Intentional precedence, but from the caller's seat the request was defeated,
        // so it gets its own outcome. Membership in childToolset is what makes "the sub-agent still
        // has them" a statement the operator can rely on rather than an inference from a name set.
        string[] restoredByRequiredTools = [.. removeTools.Where(childToolset.Contains)];

        var unremovableSet = new HashSet<string>(unremovable, StringComparer.Ordinal);
        string[] withheldNothing =
        [
            .. removeTools.Where(tool =>
                !childToolset.Contains(tool) && !beforeRemoval.Contains(tool) && !unremovableSet.Contains(tool)
            ),
        ];

        return (unremovable, withheldNothing, restoredByRequiredTools);
    }

    /// <summary>
    /// Monitors a sub-agent's output, buffering turn summaries and detecting completion.
    /// Relays completion/error results back to the parent agent.
    /// </summary>
    /// <param name="state">The sub-agent's state.</param>
    /// <param name="gateGuard">
    /// The <see cref="GateReleaseGuard"/> for the gate-acquisition epoch this monitor was
    /// started for (created by <c>SpawnAsync</c> or <c>RestartRunAsync</c> right after their
    /// respective <c>_concurrencyGate.WaitAsync</c> succeeded). Passed explicitly, rather than
    /// read from a shared field on <paramref name="state"/>, so a later restart's own guard can
    /// never be conflated with this monitor's - see <see cref="GateReleaseGuard"/>.
    /// </param>
    /// <param name="runGeneration">
    /// The run generation this monitor belongs to (0 for the initial spawn; the restart's generation
    /// otherwise). On a monitor fault, the terminal Error is recorded against this generation so a
    /// racing restart's <c>TryArmRunning</c> cannot resurrect the faulted run to Running.
    /// </param>
    /// <param name="ct">Cancellation token for this run's lifetime.</param>
    private async Task MonitorSubAgentAsync(
        SubAgentState state,
        GateReleaseGuard gateGuard,
        long runGeneration,
        CancellationToken ct
    )
    {
        string? lastTextContent = null;
        var processingReportGate = state.FinalReportGate;

        // The concurrency slot is released exactly once per gate-acquisition epoch via
        // gateGuard.ReleaseOnce (an Interlocked-guarded no-op past the first call). A single
        // monitor can observe multiple RunCompletedMessages - a background sub-agent continued
        // in place via SendMessage runs again under the same monitor - but the slot was
        // acquired once (at spawn/restart), so it must be released once: on the first
        // completion, and never again. Releasing per-completion would over-release the
        // semaphore (eventually SemaphoreFullException) and break the concurrency limit. The
        // same gateGuard instance is also held by SpawnAsync/RestartRunAsync's own failure
        // cleanup, so whichever path notices termination first is the one that actually
        // releases it.

        // Subscribers receive raw streaming deltas: the publishing middleware runs
        // upstream of the joiner, so the consolidated TextMessage never reaches here —
        // only TextUpdateMessage deltas do. Reconstruct the sub-agent's final answer by
        // accumulating deltas per generation and keeping the latest generation's text.
        var textBuilder = new StringBuilder();
        string? textGenerationId = null;

        // Whether the model actually spoke during the current run — any assistant output at all, thinking
        // included, or a tool call. This is what separates the two kinds of text-free completion (#262):
        // a run that called the model and had nothing worth returning is genuinely finished, whereas a
        // run that produced NOTHING never reached the model. The latter is what a resolution-triggered
        // child run looks like when it is not the one clearing the last outstanding tool call — it
        // completes with zero model turns by design (#227) — and it is the completion that used to settle
        // the caller with the placeholder while the real answer was still on its way. Reset per run,
        // alongside the text accumulator.
        var sawModelOutput = false;

        // Whether the parked-question latch was ARMED by this very run — i.e. this is the run that asked
        // the question. It is the second of the two shapes that must not settle the caller, and it is
        // provably NOT the same shape as the one above: a run that asks a question necessarily emitted a
        // tool call, so `sawModelOutput` is always true for it. Distinguishing the two is what keeps the
        // "did the model speak" veto from re-opening #262 on the very ordering the issue describes — the
        // parked run's OWN completion, dequeued after the answer already emptied the deferred registry.
        // Reset per run, alongside the accumulators above.
        var latchedThisRun = false;

        // Whether this monitor holds a SubAgentState.BeginCompletionEffects reservation: taken BEFORE a
        // transition can settle the run and held until the run's completion side effects are done, so no
        // instant shows a settled child that still owes them (#830). Released in the finally on any exit.
        var completionEffectsReserved = false;

        try
        {
            await foreach (var msg in state.Agent.SubscribeAsync(ct))
            {
                // A severed subscription is the monitor's ONLY channel to this run: it observes the
                // sub-agent through nothing else. A terminal recovery reason (SlowConsumer) ends the
                // stream CLEANLY — the channel is completed, not faulted — so without this branch
                // the `await foreach` simply falls through to `finally`, no catch runs, and
                // state.Completion is never resolved. Every WaitAgent/WaitForAgents/AwaitCompletionAsync
                // caller then blocks forever on a run nobody is watching. Throwing routes it through
                // the terminal catch below, which faults the latch, syncs the directory to Error and
                // persists the terminal state — the same treatment as any other monitor failure.
                // Mirrors WorkflowSession.DriveAndObserveAsync, which already pins this contract.
                if (msg is StreamRecoveryMessage recovery)
                {
                    if (recovery.Reason == StreamRecoveryReason.ReplayTruncated)
                    {
                        // Non-terminal: only the run's already-published PREFIX was withheld. This
                        // message LEADS the stream and the live tail — RunCompletedMessage included —
                        // still arrives on this same subscription, so the monitor keeps watching.
                        continue;
                    }

                    throw new InvalidOperationException(
                        $"The sub-agent's message stream was severed ({recovery.Reason}) before the run completed."
                    );
                }

                var summary = CreateTurnSummary(msg);
                if (summary != null)
                {
                    state.TurnBuffer.Enqueue(summary);
                    while (state.TurnBuffer.Count > 10)
                    {
                        _ = state.TurnBuffer.TryDequeue(out _);
                    }
                }

                // Fold this descendant's usage into the root conversation total (issue #196). Without
                // this, a sub-agent's (and workflow task's — same relay path) token spend was dropped.
                if (_usageSink is not null && msg is UsageMessage usageMessage)
                {
                    _usageSink.RecordUsage(BuildDescendantUsageRecord(usageMessage, state));

                    // Persist immediately so a late/background descendant's spend is durable even if no
                    // further primary usage event follows to flush it (#196).
                    if (_persistUsageAsync is not null)
                    {
                        _ = _persistUsageAsync();
                    }
                }

                // Track the last assistant text for the completion result. Subscribers
                // receive raw deltas, so accumulate TextUpdateMessage deltas per
                // generation; a consolidated TextMessage (non-streaming mock) is taken as-is.
                if (msg is TextUpdateMessage tu && tu.Role == Role.Assistant && !tu.IsThinking)
                {
                    // A new generation resets the accumulator so we keep only the most
                    // recent assistant message, not earlier turns' text.
                    if (!string.Equals(textGenerationId, tu.GenerationId, StringComparison.Ordinal))
                    {
                        textGenerationId = tu.GenerationId;
                        _ = textBuilder.Clear();
                    }

                    _ = textBuilder.Append(tu.Text);
                    lastTextContent = textBuilder.ToString();
                }
                else if (msg is TextMessage tm && tm.Role == Role.Assistant && !tm.IsThinking)
                {
                    textGenerationId = tm.GenerationId;
                    _ = textBuilder.Clear().Append(tm.Text);
                    lastTextContent = tm.Text;
                }

                // Deliberately broader than the text accumulator above: thinking counts, and so does a
                // tool call. The question this answers is "did the model run this turn", not "did it
                // produce a result".
                //
                // The reasoning family is listed for the same reason the streaming tool-call shapes are:
                // a reasoning-only turn is exactly the "model ran and had nothing to return" case, and on
                // several providers it is ALL that is emitted. Missing it would be the same mock-shape
                // trap as gating on the consolidated tool call — the code would look right against a mock
                // that speaks in TextUpdateMessage and be wrong against OpenAI Responses, Codex, Copilot,
                // Anthropic, and the Claude Agent SDK, which emit ReasoningUpdateMessage instead.
                // UsageMessage is included as the provider-independent backstop: every construction site
                // for all three sits downstream of an actual provider turn, so none can appear for the
                // zero-model-turn run this flag exists to identify.
                if (
                    msg
                    is TextMessage { Role: Role.Assistant }
                        or TextUpdateMessage { Role: Role.Assistant }
                        or ToolCallMessage
                        or ToolCallUpdateMessage
                        or ToolsCallMessage
                        or ToolsCallUpdateMessage
                        or ReasoningMessage
                        or ReasoningUpdateMessage
                        or UsageMessage
                )
                {
                    sawModelOutput = true;
                }

                // Latch the parking from the ORDERED message stream, ahead of the run completion it
                // belongs to (#262), off the DEFERRED PLACEHOLDER rather than the tool call itself.
                //
                // The tool call is not observable here. MessagePublishingMiddleware sits UPSTREAM of the
                // joiner (this loop's pipeline is Provider -> MessageTransformation -> JsonFragment ->
                // Publishing -> Joiner -> ToolCall), so a subscriber sees a streaming provider's
                // ToolCallUpdateMessage chunks and never the consolidated ToolCallMessage the joiner
                // builds downstream. Only an agent that emits the consolidated shape itself would arm
                // such a gate, which is why Anthropic and OpenAI chat-completions — the majority of
                // deployments — would not have armed one at all.
                //
                // The placeholder has no such gap: MultiTurnAgentLoop publishes it from its OWN tool
                // execution, below the joiner, identically for every provider, and AskUserQuestion
                // returns Deferred for every well-formed call. It is also strictly better evidence — it
                // says the run DID park, not that it was about to — so a malformed call that fails
                // argument validation and returns an inline error never arms it. And unlike the loop's
                // live deferred-call registry, a delivered message cannot be erased by the answer
                // arriving: that erasure is precisely the race this whole fix exists to close.
                if (
                    msg is ToolCallResultMessage { IsDeferred: true } deferredAsk
                    && string.Equals(
                        deferredAsk.ToolName,
                        AskUserQuestionToolProvider.ToolName,
                        StringComparison.Ordinal
                    )
                )
                {
                    state.LatchParkedOnQuestion();
                    latchedThisRun = true;
                }

                if (msg is RunCompletedMessage rcm)
                {
                    state.LastResult = lastTextContent;

                    // A run reporting HasPendingMessages == false is not necessarily done: a child that
                    // just deferred on its own AskUserQuestion reports the exact same flag value (it only
                    // tracks queued NEXT-turn inputs — see MultiTurnAgentBase.CompleteRunAsync), yet its
                    // loop (state.Agent) still holds the deferred call live in its own registry. Compute
                    // that HERE, before deciding whether to release the concurrency slot, so the decision
                    // and HandleRunCompletionAsync's own terminal/non-terminal branching never disagree.
                    if (BeforeClassifyingRunCompletionForTest is { } beforeClassify)
                    {
                        await beforeClassify(state, rcm);
                    }

                    processingReportGate = state.FinalReportGate;
                    // Reserve before taking RunTransition: Inspect holds the gate lock while
                    // reading state, so reversing that order would deadlock admission.
                    using var completionReservation = processingReportGate?.ReserveWork();
                    await state.RunTransition.WaitAsync(ct);
                    CompletionSideEffects? sideEffects;
                    try
                    {
                        if (state.AdmittedRunId is { } admittedRunId && admittedRunId != rcm.CompletedRunId)
                        {
                            lastTextContent = null;
                            textGenerationId = null;
                            sawModelOutput = false;
                            latchedThisRun = false;
                            _ = textBuilder.Clear();
                            continue;
                        }

                        var awaitingQuestion =
                            !rcm.HasPendingMessages && !rcm.IsError && await HasPendingAskUserQuestionAsync(state);

                        // The window this closes (#262) opens the instant the question is resolved and closes
                        // when the answer-triggered work produces its text: awaitingQuestion is already false
                        // (the registry was emptied by the resolution), yet this run has nothing to hand back,
                        // so the terminal branch would settle the caller with "(no text response)" and discard
                        // the real answer that follows.
                        //
                        // TWO different runs can land here, and they are non-terminal for DIFFERENT reasons, so
                        // they are gated separately. Collapsing them into one test is what re-opens #262:
                        //
                        //   A. `latchedThisRun` — the parked run's OWN completion, dequeued after the answer
                        //      already emptied the deferred registry. This is the precise ordering the issue
                        //      describes. Such a run necessarily emitted the AskUserQuestion tool call, so
                        //      `sawModelOutput` is ALWAYS true for it and the veto below would wrongly call it
                        //      terminal. It cannot be a disguised deadlock: reaching here means the question
                        //      was resolved (awaitingQuestion false while ParkedOnQuestion is true), and a
                        //      resolution always enqueues the follow-on run that carries the answer.
                        //
                        //   B. `!sawModelOutput` — a run that never reached the model at all: the
                        //      zero-model-turn shape a resolution-triggered child run has when it is not the
                        //      one clearing the last outstanding call (#227). Here the veto is what keeps the
                        //      branch narrow, because a run that DID call the model and merely produced no
                        //      returnable text (a thinking-only turn) is genuinely finished and must settle —
                        //      absorbing that one would hang the caller whenever it was the agent's last word.
                        //
                        // Bounded to at most one A plus one B per parking: only one run can arm the latch, and
                        // B consumes it (see HandleRunCompletionAsync).
                        var awaitingAnswerText =
                            !awaitingQuestion
                            && !rcm.HasPendingMessages
                            && !rcm.IsError
                            && lastTextContent is null
                            && state.ParkedOnQuestion
                            && (latchedThisRun || !sawModelOutput);

                        // A reusable loop can still be holding queued input or an unresolved delayed cause
                        // when this completion arrives. That is another run about to start on the SAME loop,
                        // so settling here would resolve the caller early and hand back a partial answer.
                        var pendingWork =
                            rcm.HasPendingMessages || state.Agent is MultiTurnAgentLoop { HasPendingLoopWork: true };
                        if (pendingWork && !awaitingQuestion && !awaitingAnswerText)
                        {
                            lastTextContent = null;
                            textGenerationId = null;
                            sawModelOutput = false;
                            latchedThisRun = false;
                            _ = textBuilder.Clear();
                            continue;
                        }

                        // Release the slot BEFORE the (possibly slow/backpressured) parent relay in
                        // HandleRunCompletionAsync — but ONLY for a genuinely TERMINAL completion. A
                        // nonterminal completion — either HasPendingMessages (another run will follow) or a
                        // parked AskUserQuestion (the SAME loop/provider stay live awaiting the human's
                        // answer) — keeps this sub-agent's resources busy, so releasing its permit now would
                        // let another sub-agent start while this one is still active, exceeding
                        // MaxConcurrentSubAgents. The permit is held until the run truly ends: the terminal
                        // completion here, or the monitor's finally if the stream ends first. Idempotent, so
                        // that fallback release is a safe no-op afterward.
                        if (!rcm.HasPendingMessages && !awaitingQuestion && !awaitingAnswerText)
                        {
                            gateGuard.ReleaseOnce(_concurrencyGate);
                        }

                        state.BeginCompletionEffects();
                        completionEffectsReserved = true;
                        sideEffects = await HandleRunCompletionAsync(
                            state,
                            rcm,
                            lastTextContent,
                            awaitingQuestion,
                            awaitingAnswerText,
                            latchedThisRun,
                            processingReportGate
                        );
                    }
                    finally
                    {
                        _ = state.RunTransition.Release();
                    }

                    if (AfterSettlingRunCompletionForTest is { } afterSettle)
                    {
                        await afterSettle(state, rcm);
                    }

                    // Performed OFF the run-transition gate, deliberately. Everything above is the
                    // transition itself — immutable, in-memory, and quick. What is left talks to the
                    // child's store and to the parent's inbox, and either peer can block for as long as
                    // it likes. Holding the gate across them would make the very next run of this warm
                    // child — a direct follow-up, or a delayed tool result arriving — wait on the
                    // parent's backpressure, since run admission takes the same gate. The monitor is
                    // sequential per child, so awaiting them HERE keeps them ordered and keeps them this
                    // monitor's work: the bounded MonitorTask awaits in DisposeAsync/RestartRunAsync
                    // still own their lifetime, and nothing is left detached.
                    if (sideEffects is { } effects)
                    {
                        var notificationFailure = await RunCompletionSideEffectsAsync(state, effects, ct);
                        if (notificationFailure is not null)
                        {
                            await state.RunTransition.WaitAsync(ct);
                            try
                            {
                                _logger.LogError(
                                    notificationFailure,
                                    "Failed to deliver descendant question for sub-agent {AgentId}, run {RunId}",
                                    state.AgentId,
                                    rcm.CompletedRunId
                                );
                                // A delayed answer may start without changing the lifecycle epoch: the
                                // parked child is already Running. Compare actual run ownership instead,
                                // and commit the fault/permit release atomically with admission.
                                if (
                                    state.CurrentRunGeneration == runGeneration
                                    && (state.AdmittedRunId is null || state.AdmittedRunId == rcm.CompletedRunId)
                                    && state.MarkRunFaulted(runGeneration)
                                )
                                {
                                    state.SendToParentError = $"Monitor failed: {notificationFailure.Message}";
                                    _ = state.TryCompleteWithException(notificationFailure);
                                    gateGuard.ReleaseOnce(_concurrencyGate);
                                    effects = new CompletionSideEffects(
                                        state.LifecycleEpoch,
                                        AgentCollaborationStatuses.Error,
                                        DescendantQuestionText: null,
                                        ParentRelayText: null,
                                        FinalReportGate: processingReportGate
                                    );
                                }
                                else
                                {
                                    // The old run still owes its relay, but cannot fault a successor.
                                    effects = effects with
                                    {
                                        DescendantQuestionText = null,
                                    };
                                }
                            }
                            finally
                            {
                                _ = state.RunTransition.Release();
                            }

                            _ = await RunCompletionSideEffectsAsync(state, effects, ct);
                            // Retain the subscription even for a current-owner notification failure:
                            // a later answer can reactivate this warm loop and must still be observed.
                        }
                    }

                    completionEffectsReserved = false;
                    state.EndCompletionEffects();

                    lastTextContent = null;
                    textGenerationId = null;
                    sawModelOutput = false;
                    latchedThisRun = false;
                    _ = textBuilder.Clear();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled child cannot supply its final report.
            processingReportGate?.Fail();
        }
        catch (ChannelClosedException)
        {
            // Subscription channel closed before the child could settle.
            processingReportGate?.Fail();
        }
        catch (Exception ex)
        {
            // Record the fault as a generation-aware terminal Error (not a raw Status write): a restarted
            // run's monitor can fault before RestartRunAsync's TryArmRunning(runGeneration) executes, and
            // that publish must observe this generation's terminal record and refuse to overwrite Error
            // with Running (which would advertise a dead run).
            processingReportGate?.Fail();
            if (!completionEffectsReserved)
            {
                state.BeginCompletionEffects();
                completionEffectsReserved = true;
            }

            var faulted = state.MarkRunFaulted(runGeneration);
            state.SendToParentError = $"Monitor failed: {ex.Message}";
            _logger.LogError(ex, "Error monitoring sub-agent {AgentId}", state.AgentId);

            if (faulted)
            {
                // The run is terminally Error, so the collaboration directory must say so too. Left at
                // "running", every other agent in the hierarchy still sees this child as live: a steer
                // or a completion barrier addressed to it would wait on a run that can never answer.
                // Reached only when MarkRunFaulted(runGeneration) accepted THIS generation as the
                // terminal one, so a newer restart's Running publish is never clobbered. Routed through
                // the same captured-then-performed shape as a graceful terminal so its store write and
                // its status publish obey the same staleness rule.
                _ = await RunCompletionSideEffectsAsync(
                    state,
                    new CompletionSideEffects(
                        state.LifecycleEpoch,
                        AgentCollaborationStatuses.Error,
                        DescendantQuestionText: null,
                        ParentRelayText: null,
                        FinalReportGate: processingReportGate
                    ),
                    CancellationToken.None
                );
            }

            // Fault the completion latch: the run ended here without ever producing a
            // RunCompletedMessage, so nothing else will resolve it, and an
            // AwaitCompletionAsync/ObserveCompletionAsync waiter would otherwise hang
            // forever. TryCompleteWithException is a no-op if already resolved.
            _ = state.TryCompleteWithException(ex);
        }
        finally
        {
            // Fallback: if no completion was ever handled (the stream ended, was
            // cancelled, or faulted before any RunCompletedMessage), the slot still
            // needs releasing. ReleaseOnce is idempotent, so this is a no-op when
            // a completion already released it.
            gateGuard.ReleaseOnce(_concurrencyGate);
            if (completionEffectsReserved)
            {
                state.EndCompletionEffects();
            }
        }
    }

    /// <summary>
    /// Installs the loop's run-admission callback for this gate epoch. Every run the loop starts —
    /// the first one, a direct continuation, or a delayed tool result — passes through here before the
    /// loop can call its provider, so a warm loop reacquires its concurrency permit and republishes its
    /// Running status instead of silently resuming on a slot it already gave back.
    /// </summary>
    private void ConfigureRunAdmission(SubAgentState state, GateReleaseGuard gateGuard)
    {
        state.AdmittedRunId = null;
        if (state.Agent is not MultiTurnAgentLoop loop)
        {
            return;
        }

        loop.AdmitRunAsync = async (runId, ct) =>
        {
            var reportGate = state.FinalReportGate;
            using var reservation = reportGate?.ReserveWork();
            long? reactivatedEpoch = null;
            try
            {
                await state.RunTransition.WaitAsync(ct);
                try
                {
                    await gateGuard.AcquireIfReleasedAsync(_concurrencyGate, ct);
                    state.AdmittedRunId = runId;
                    if (state.Status != SubAgentStatus.Running)
                    {
                        state.ResetCompletionIfFinished();
                        state.ResetLifecycleCts();
                        state.ReactivateCurrentEpoch();
                        reactivatedEpoch = state.LifecycleEpoch;
                    }

                    SyncCollaborationStatus(state.AgentId, AgentCollaborationStatuses.Running);
                }
                finally
                {
                    _ = state.RunTransition.Release();
                }
            }
            catch
            {
                reportGate?.Fail();
                throw;
            }

            // A warm loop restarting on its own (a direct input or a delayed tool result) is running again
            // too, recorded for the same reason and in the same unawaited way as in RestartRunAsync (#868).
            if (reactivatedEpoch is { } epoch)
            {
                _ = PersistLifecycleStateAsync(state, epoch);
            }
        };
    }

    /// <summary>
    /// Everything a settled run completion still owes the world OUTSIDE this manager — the child's
    /// store, the collaboration directory, the parent's inbox — captured as immutable values at the
    /// instant the transition committed.
    /// </summary>
    /// <remarks>
    /// Capturing rather than performing is what lets the monitor drop the run-transition gate first.
    /// Every field is a value, never a re-read of live state, so a slow effect can no longer pick up a
    /// NEWER run's text, status, or relay preference and hand it back as if it belonged to the run that
    /// produced it.
    /// </remarks>
    /// <param name="LifecycleEpoch">
    /// The status transition these effects describe. Only <see cref="TerminalStatus"/> and the durable
    /// push are gated on it still being current: a parent relay reports what a specific run produced, so
    /// it stays owed even once a newer run has started.
    /// </param>
    /// <param name="TerminalStatus">
    /// The collaboration status to publish, and the signal that a durable terminal push is owed. Null
    /// for a non-terminal completion, which changes no status at all.
    /// </param>
    /// <param name="DescendantQuestionText">The pending-question notification to raise, or null.</param>
    /// <param name="ParentRelayText">
    /// The text to relay to the parent, or null when there is nothing to relay — either the sub-agent
    /// does not relay on completion, or the relay was already claimed by an observer. The claim is
    /// decided under the gate, so exactly-once per completing run is settled before this is handed back.
    /// </param>
    /// <param name="FinalReportGate">The captured per-operation gate, or null for ordinary runs.</param>
    private sealed record CompletionSideEffects(
        long LifecycleEpoch,
        string? TerminalStatus,
        string? DescendantQuestionText,
        string? ParentRelayText,
        FinalReportCompletionGate? FinalReportGate = null
    );

    /// <summary>
    /// Performs a settled completion's captured side effects, OUTSIDE the run-transition gate.
    /// </summary>
    /// <remarks>
    /// Ordering is the monitor's, not a queue's: one monitor per child processes completions in
    /// sequence, so awaiting this inline keeps the effects of successive completions in order without
    /// retaining anything. The epoch re-reads are the price of running out here — a newer run can be
    /// admitted while the store call is still in flight, and a status published after that would tell
    /// the rest of the hierarchy a live delegate had finished.
    /// </remarks>
    private async Task<Exception?> RunCompletionSideEffectsAsync(
        SubAgentState state,
        CompletionSideEffects effects,
        CancellationToken ct
    )
    {
        // The monitor holds its reservation through this entire method, including
        // the final parent enqueue. Fault recovery may call us after Fail(), when
        // taking another reservation would be rejected.
        var reportGate = effects.FinalReportGate;
        try
        {
            if (effects.DescendantQuestionText is { } questionText)
            {
                // Surface a descendant's pending question to the root conversation immediately (#246): the
                // client navigates only on this distinct kind (never SubAgentCompletion/ClientNotification),
                // and this fires regardless of NotifyParentOnCompletion — a foreground (blocking) spawn's
                // caller is still parked awaiting the child's Task, so this is the ONLY way the human learns
                // the conversation needs their input rather than appearing to hang. SourceToolCallId is THIS
                // state's own agent id: a completion is handled once per level of nesting, so whichever
                // level's direct child actually parked is the one attributed here, however deep it sits.
                try
                {
                    var notification = NotifyMessage.Create(
                        NotifyKinds.DescendantQuestion,
                        detail: questionText,
                        sourceToolName: "Agent",
                        sourceToolCallId: state.AgentId,
                        label: state.Name ?? state.TemplateName
                    );
                    // Interactive deferrals are unsupported for a final-report operation. Do not
                    // reroute this root-scoped notification through the immediate parent, or allow
                    // an untracked question to enter the root after the operation closes.
                    if (reportGate is not null)
                    {
                        throw new InvalidOperationException("A gated final-report child cannot await a question.");
                    }

                    await _descendantQuestionSink(notification, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // Return only this delivery failure to the monitor for run-owned classification.
                    // Do not let it escape to the subscription-wide catch and fault a newer run.
                    reportGate?.Fail();
                    return ex;
                }
            }

            if (effects.TerminalStatus is { } terminalStatus)
            {
                // Push the terminal transition through the child's OWN store now, causally, rather than
                // relying on the child's next metadata write — a background sub-agent that never receives
                // another message never writes metadata again, and the exact terminal status/timestamp
                // must still be persisted.
                await PersistLifecycleStateAsync(state, effects.LifecycleEpoch);

                // Re-read, not carried across the await: the push above can be held by a slow store for as
                // long as that store likes, and a follow-up run admitted in the meantime has already
                // published Running. Publishing "completed" over it would leave every other agent in the
                // hierarchy addressing a live delegate as finished. The directory entry stays live either
                // way — a completed background sub-agent is still addressable, and a message restarts it.
                await state.RunTransition.WaitAsync(ct);
                try
                {
                    if (state.IsCurrentLifecycleEpoch(effects.LifecycleEpoch))
                    {
                        SyncCollaborationStatus(state.AgentId, terminalStatus);
                    }
                }
                finally
                {
                    _ = state.RunTransition.Release();
                }
            }

            if (effects.ParentRelayText is { } relayText)
            {
                // NOT epoch-gated. This reports what one specific run produced, and that debt survives the
                // child moving on: suppressing it because a newer run started would silently drop a
                // background sub-agent's only answer.
                await SendToParentAsync(state, relayText, reportGate);
            }

            return null;
        }
        catch
        {
            reportGate?.Fail();
            throw;
        }
    }

    /// <summary>
    /// Settles a sub-agent run completion under the caller's run-transition gate: resolves the
    /// synchronous completion signal, flips the terminal status, and CAPTURES — without performing —
    /// the ordered side effects the completion still owes.
    /// </summary>
    /// <param name="state">The sub-agent's state.</param>
    /// <param name="rcm">The run-completion message the monitor just observed.</param>
    /// <param name="lastTextContent">The run's last accumulated assistant text, if any.</param>
    /// <param name="awaitingQuestion">
    /// Precomputed by the monitor loop (via <see cref="HasPendingAskUserQuestionAsync"/>) BEFORE this
    /// call, so the concurrency-gate release decision and this method's terminal/non-terminal branching
    /// always agree on the same answer for the same <see cref="RunCompletedMessage"/>.
    /// </param>
    /// <param name="awaitingAnswerText">
    /// Also precomputed by the monitor loop: true for a completion that lands after this sub-agent's
    /// parked question was resolved and carries nothing for the caller (#262) — either the parked run's
    /// own completion or a later run that never reached the model. Non-terminal for the same reason
    /// <paramref name="awaitingQuestion"/> is — the caller's real result has not arrived yet — but
    /// silent, because the human has already answered. Bounded per parking; see the branch body.
    /// </param>
    /// <param name="latchedThisRun">
    /// Whether the completing run is the one that ASKED the question. Distinguishes the two absorbed
    /// shapes, which have different justifications and therefore different bounds: see the branch body.
    /// </param>
    /// <param name="reportGate">The gate captured for this completion before entering RunTransition.</param>
    /// <returns>
    /// The side effects to perform once the gate is released, or null when this completion owes none.
    /// </returns>
    private async Task<CompletionSideEffects?> HandleRunCompletionAsync(
        SubAgentState state,
        RunCompletedMessage rcm,
        string? lastTextContent,
        bool awaitingQuestion,
        bool awaitingAnswerText,
        bool latchedThisRun,
        FinalReportCompletionGate? reportGate
    )
    {
        // A run with queued input has not finished the logical work. Keep its completion latch
        // pending; the reusable loop and its provider remain alive across both completions.
        if (rcm.HasPendingMessages)
        {
            return null;
        }

        if (awaitingQuestion)
        {
            // A child that just deferred on its own AskUserQuestion reports the exact same
            // HasPendingMessages == false a genuinely finished run would (that flag only tracks queued
            // NEXT-turn inputs — see MultiTurnAgentBase.CompleteRunAsync), yet the loop itself
            // (state.Agent) still holds the deferred call live in its own registry — it is NOT done.
            // Treat this as explicitly non-terminal: never flip the sub-agent's status, persist a
            // Completed/Error state, or dispose its owned provider — the loop must stay exactly as it
            // is so that resolving the deferred call (whichever path does so) starts a new run against
            // the SAME live provider, not a rebuilt one. Above all, never resolve state.Completion here:
            // a foreground caller blocked on it must keep waiting for the REAL answer, and the answer's
            // eventual run is what performs the one true final completion (see the non-awaiting branch
            // below, invoked again for that later RunCompletedMessage).
            var awaitingResultText =
                $"<sub-agent name=\"{AttributeValue(state.Name ?? state.TemplateName)}\" "
                + $"template=\"{AttributeValue(state.TemplateName)}\" id=\"{state.AgentId}\">\n"
                + $"[AwaitingAnswer] Task: {state.Task}\n"
                + $"Result: (awaiting the human's answer to a pending question)\n"
                + $"</sub-agent>";

            // The notification and the optional parent relay are handed back rather than performed:
            // this branch changes no status, so it owes only outbound work, and that work must not
            // hold the gate the child's answer-carrying run needs to be admitted through.
            return new CompletionSideEffects(
                state.LifecycleEpoch,
                TerminalStatus: null,
                DescendantQuestionText: awaitingResultText,
                ParentRelayText: state.NotifyParentOnCompletion ? awaitingResultText : null,
                FinalReportGate: reportGate
            );
        }

        if (awaitingAnswerText)
        {
            // The question has been answered — the loop is already running (or about to run) the turn
            // that carries the answer — but THIS completion has nothing to hand the caller. Settling it
            // here would resolve the one-shot latch with the "(no text response)" placeholder and
            // permanently discard the real answer (#262). Stay non-terminal in exactly the way the parked
            // branch above does: leave the latch unresolved, the status Running, the loop and owned
            // provider alive, and the concurrency permit held — but send NO descendant-question
            // notification, since nothing is pending for the human.
            //
            // The two absorbed shapes are bounded differently, because their guarantees differ:
            //
            //   A. `latchedThisRun` — the asking run's own completion. A follow-on run is GUARANTEED:
            //      the loop parks the run BEFORE publishing its completion (MultiTurnAgentLoop marks and
            //      decides together inside the delayed-call coordinator), so any resolution that lands
            //      from here on mints a child run — and landing here at all means one did, since the
            //      registry is empty while the latch says it was parked. Keep the latch armed, because
            //      that follow-on run may itself be a zero-turn sibling (#227) that still needs
            //      absorbing. Self-bounding: only one run per parking can arm the latch.
            //
            //   B. otherwise — a zero-model-turn run. Nothing guarantees a further run here, so CONSUME
            //      the latch: a second text-free run must be allowed to settle the caller rather than be
            //      swallowed too.
            //
            // The bound matters because the failure it prevents is silent. A caller that never settles
            // also never leaves Running and never releases its permit, permanently shrinking
            // MaxConcurrentSubAgents — and unlike the parked branch, this one deliberately raises no
            // descendant-question notification for anyone to notice.
            if (!latchedThisRun)
            {
                state.ClearParkedOnQuestion();
            }

            _logger.LogDebug(
                "Sub-agent {AgentId} completed a run with no assistant text while awaiting the output of "
                    + "its answered question; keeping it non-terminal so the real answer can settle it.",
                state.AgentId
            );
            return null;
        }

        // This completion is the one that settles the caller, so the parked latch has done its job.
        // Clearing it here (rather than at resolution) is what makes the latch span exactly the interval
        // between parking and the arrival of a real answer-derived result — a background sub-agent
        // continued in place can park again later and get the same protection.
        state.ClearParkedOnQuestion();

        // Settle this run against continuation admission. Drain or cancel an outstanding send lease
        // before publishing the idle outcome; a cancelled admission is redelivered by SendMessageAsync.
        // Provider lifetime is independent of this run outcome.
        await state.BeginTerminalDisposalAsync(rcm.IsError, rcm.ErrorCode);

        // The identity of the transition just published, captured while it is unambiguously current.
        // Everything the caller performs afterwards carries it, so a status that lands after a newer
        // run was admitted can recognise itself as stale instead of overwriting that run.
        var lifecycleEpoch = state.LifecycleEpoch;

        // A completed run leaves its loop reusable: direct inputs and delayed tool results can
        // start another run without passing through RestartRunAsync. The provider belongs to that
        // loop, not to this completion. Shutdown/rebuild disposes it after stopping the loop.
        state.EndTerminalDisposal();

        string resultText;
        if (rcm.IsError)
        {
            resultText =
                $"<sub-agent name=\"{AttributeValue(state.Name ?? state.TemplateName)}\" "
                + $"template=\"{AttributeValue(state.TemplateName)}\" id=\"{state.AgentId}\">\n"
                + $"[Error] Task: {state.Task}\n"
                + $"Error: {rcm.ErrorMessage}\n"
                + $"</sub-agent>";

            // Fault the synchronous waiter (if any); a background spawn observes
            // this fault via ObserveCompletionFaults so it is never unobserved.
            _ = state.TryCompleteWithException(
                new SubAgentExecutionException(state.AgentId, state.TemplateName, rcm.ErrorMessage)
            );
        }
        else
        {
            // Genuinely terminal at this point: a run still parked on a question, and the first
            // zero-model-turn run after that question's resolution, both returned early above. The
            // placeholder is therefore still reached by a run that never parked, by a run that called the
            // model and had nothing to say, and by a second consecutive zero-turn run — never by the one
            // completion that sits between a resolution and the answer's own text (#262). Both of those
            // narrowings are deliberate: absorbing every text-free run, or absorbing them without limit,
            // would trade this bug for a silent deadlock.
            var result = lastTextContent ?? "(no text response)";

            // name is the address the parent spawned this agent under (ADR 0019); the template it came
            // from rides under its own attribute. Until now name carried the template, so a parent that
            // spawned "reviewer" was told "general-purpose finished" and had to reconcile the id itself.
            // SubAgentResultParser reads only the id, so the extra attribute costs no consumer anything.
            resultText =
                $"<sub-agent name=\"{AttributeValue(state.Name ?? state.TemplateName)}\" "
                + $"template=\"{AttributeValue(state.TemplateName)}\" id=\"{state.AgentId}\">\n"
                + $"[Completed] Task: {state.Task}\n"
                + $"Result: {result}\n"
                + $"</sub-agent>";

            _ = state.TryCompleteWithResult(result);
        }

        // Claim-and-record, not a bare read: an observer arming concurrently must either win (we relay
        // nothing, it delivers) or lose (we relay, its arm is rejected). See
        // SubAgentState.TryClaimCompletionRelay. Claimed HERE, under the gate, rather than when the
        // relay is finally performed: exactly-once for this completing run is decided at the same
        // instant as the transition it belongs to, so deferring the send itself cannot widen the race.
        var relayText = state.TryClaimCompletionRelay() ? resultText : null;

        return new CompletionSideEffects(
            lifecycleEpoch,
            rcm.IsError ? AgentCollaborationStatuses.Error : AgentCollaborationStatuses.Completed,
            DescendantQuestionText: null,
            relayText,
            reportGate
        );
    }

    /// <summary>
    /// Mirrors the same pending-question check <c>MultiTurnAgentPool.HasPendingAskUserQuestionAsync</c>
    /// performs for pooled top-level agents: true when the child's own loop (not its now-possibly-disposed
    /// owned provider) still has a deferred <see cref="AskUserQuestionToolProvider.ToolName"/> call
    /// parked. Returns false for any non-<see cref="MultiTurnAgentLoop"/> agent (degrades gracefully
    /// rather than throwing).
    /// </summary>
    private static async Task<bool> HasPendingAskUserQuestionAsync(SubAgentState state)
    {
        if (state.Agent is not MultiTurnAgentLoop loop)
        {
            return false;
        }

        var deferred = await loop.GetDeferredToolCallsAsync();
        return deferred.Any(d =>
            string.Equals(d.FunctionName, AskUserQuestionToolProvider.ToolName, StringComparison.Ordinal)
        );
    }

    /// <summary>
    /// Whether any sub-agent in this manager's tree holds work that only this process can finish: one
    /// that is queued or running, or one whose loop still holds a deferred call or live sub-agents of its
    /// own (<see cref="MultiTurnAgentLoop.HasLiveWorkAsync"/>). A finished child's loop is read too, rather
    /// than trusting its status alone. Used by the pool's idle unload and by
    /// <see cref="ReleaseFinishedAgentsAsync"/> (#830).
    /// </summary>
    public async ValueTask<bool> HasLiveWorkAsync(CancellationToken ct = default)
    {
        if (!_queuedSpawns.IsEmpty)
        {
            return true;
        }

        foreach (var state in _agents.Values)
        {
            if (!IsTerminal(state.Status))
            {
                return true;
            }

            if (state.Agent is MultiTurnAgentLoop loop && await loop.HasLiveWorkAsync(ct))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Frees the loops of sub-agents, anywhere in this manager's tree, whose run ended at or before
    /// <paramref name="finishedBefore"/> and that hold no live work (#830). A released sub-agent stays
    /// registered with its status, name and last result; the next message to it rebuilds its loop from
    /// its transcript, through the same rebuild a restart does after a failed one (see
    /// <see cref="RestartRunAsync"/>). A viewer following it waits for that rebuild.
    /// </summary>
    /// <param name="finishedBefore">Only sub-agents whose run ended at or before this time are released.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many sub-agents were released.</returns>
    public async Task<int> ReleaseFinishedAgentsAsync(DateTimeOffset finishedBefore, CancellationToken ct = default)
    {
        var released = 0;
        foreach (var state in _agents.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposeStarted) != 0)
            {
                break;
            }

            // Anything else (a released child's stand-in) has no loop to free.
            if (state.Agent is not MultiTurnAgentLoop loop)
            {
                continue;
            }

            if (state.TerminalAtUtc <= finishedBefore && await TryReleaseAsync(state, loop, ct))
            {
                released++;
            }
            else if (loop.SubAgentManager is { } nested)
            {
                released += await nested.ReleaseFinishedAgentsAsync(finishedBefore, ct);
            }
        }

        return released;
    }

    /// <summary>
    /// Closes this manager to new work, for the pool's idle unload of its conversation (#830), unless
    /// something in its tree is still live. The pool reads live work before it takes its lock, so without
    /// this a message that restarts a finished sub-agent (from its focused view, the to-do board, or
    /// another agent) could land between that read and the disposal, and be killed by it. Called under
    /// the pool's lock, this refuses while a sub-agent is queued, starting, or not
    /// <see cref="SubAgentState.IsSettled"/>, or while a message is in flight. Otherwise it refuses every later message and spawn with an
    /// <see cref="ObjectDisposedException"/>, as the disposal that follows would.
    /// </summary>
    /// <returns><see langword="true"/> when the manager is closed; the caller then disposes it.</returns>
    public bool TryQuiesce()
    {
        lock (_spawnQueue)
        {
            if (_quiesced)
            {
                return true;
            }

            if (
                _messagesInFlight > 0
                || _spawnsStarting > 0
                || !_queuedSpawns.IsEmpty
                || _agents.Values.Any(s => !s.IsSettled)
            )
            {
                return false;
            }

            List<SubAgentManager> closed = [];
            foreach (var state in _agents.Values)
            {
                if (state.Agent is not MultiTurnAgentLoop { SubAgentManager: { } nested })
                {
                    continue;
                }

                if (!nested.TryQuiesce())
                {
                    foreach (var reopened in closed)
                    {
                        reopened.Reopen();
                    }

                    return false;
                }

                closed.Add(nested);
            }

            _quiesced = true;
            return true;
        }
    }

    /// <summary>
    /// Undoes a <see cref="TryQuiesce"/> that a sibling's refusal made moot, down the whole tree it closed.
    /// </summary>
    private void Reopen()
    {
        lock (_spawnQueue)
        {
            _quiesced = false;
            foreach (var state in _agents.Values)
            {
                if (state.Agent is MultiTurnAgentLoop { SubAgentManager: { } nested })
                {
                    nested.Reopen();
                }
            }
        }
    }

    /// <summary>Whether this manager has no sub-agents at all, registered or queued.</summary>
    internal bool IsEmpty => _agents.IsEmpty && _queuedSpawns.IsEmpty;

    /// <summary>
    /// Registers again the finished sub-agents this manager's parent had before its loop was rebuilt
    /// (#868), as an idle release leaves them (<see cref="TryReleaseAsync"/>): listed with their status
    /// and last result, and rebuilt from their transcript by the next message. Read from each child's
    /// <see cref="SubAgentRecord"/>. A child that was still running, or stopped by host shutdown, stays
    /// unregistered, as before. Called by the owning loop while it recovers, before it is ready.
    /// </summary>
    /// <remarks>
    /// Never throws except for cancellation: the loop's startup treats any other exception as a failed
    /// history recovery. A child that cannot be restored is skipped with a warning.
    /// </remarks>
    /// <returns>How many sub-agents were registered.</returns>
    internal async Task<int> RestoreFinishedAgentsAsync(CancellationToken ct)
    {
        if (_ordinals.Store is not { } store)
        {
            return 0;
        }

        IReadOnlyList<string> threadIds;
        try
        {
            threadIds = await ConversationThreadIdLookup.ListThreadIdsByPrefixAsync(
                store,
                _ordinals.ScopedThreadIdPrefix,
                ct
            );
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not list the sub-agent transcripts of {ParentThreadId}; its finished sub-agents are not restored",
                _parentAgent.ThreadId
            );
            return 0;
        }

        var restored = 0;
        foreach (var threadId in threadIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await TryRestoreFinishedAgentAsync(store, threadId, ct))
                {
                    restored++;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not restore sub-agent thread {ChildThreadId}; skipped", threadId);
            }
        }

        _logger.LogInformation(
            "Restored {RestoredCount} finished sub-agents of {ParentThreadId} from {CandidateCount} transcripts",
            restored,
            _parentAgent.ThreadId,
            threadIds.Count
        );
        return restored;
    }

    /// <summary>
    /// Resolves a deferred call (an <c>AskUserQuestion</c>) parked on the sub-agent whose transcript is
    /// <paramref name="threadId"/>, at any depth below this manager, after a restart. A restart leaves such a
    /// sub-agent unregistered (it was running when its parent went away) or registered without a loop, and
    /// the same holds for each parent between it and this manager. Each one on the path is registered from
    /// its <see cref="SubAgentRecord"/> if needed and its loop rebuilt from its transcript, which parks the
    /// call again, and then the call is resolved on the rebuilt loop. A sub-agent with a live loop is used as
    /// it is.
    /// </summary>
    /// <returns>
    /// The loop's outcome. <see cref="ResolveToolCallOutcome.NotFound"/> when the thread is not a sub-agent
    /// below this manager, cannot be rebuilt, or never parked the call; <see cref="ResolveToolCallOutcome.Duplicate"/>
    /// or <see cref="ResolveToolCallOutcome.Conflict"/> when its transcript already holds the answer. Those three
    /// leave every sub-agent and record as they were.
    /// </returns>
    public async Task<ResolveToolCallOutcome> TryResolveToolCallAsync(
        string threadId,
        string toolCallId,
        string result,
        bool isError = false,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(threadId);
        ArgumentException.ThrowIfNullOrEmpty(toolCallId);
        ArgumentNullException.ThrowIfNull(result);

        // A live loop decides for itself; its newest deferral may not be saved yet.
        if (LiveLoop(threadId) is { } live)
        {
            return await live.TryResolveToolCallAsync(toolCallId, result, isError, ct: ct);
        }

        // Waking registers and restarts sub-agents, so a stale or repeated answer must be refused before it.
        var saved = await SavedCallStateAsync(threadId, toolCallId, result, isError, ct);
        if (saved is { } refused)
        {
            return refused;
        }

        var loop = await WakeAsync(threadId, MaxWakeDepth, ct);
        return loop is null
            ? ResolveToolCallOutcome.NotFound
            : await loop.TryResolveToolCallAsync(toolCallId, result, isError, ct: ct);
    }

    // Bounds the walk up a chain of records, so a corrupt record that names itself cannot loop forever.
    private const int MaxWakeDepth = 32;

    /// <summary>The live loop on <paramref name="threadId"/> at any depth below this manager; null when there is none.</summary>
    private MultiTurnAgentLoop? LiveLoop(string threadId)
    {
        foreach (var state in _agents.Values)
        {
            if (state.Agent is not MultiTurnAgentLoop loop || state.HasDisposedAgentLoop)
            {
                continue;
            }

            if (string.Equals(loop.ThreadId, threadId, StringComparison.Ordinal))
            {
                return loop;
            }

            if (loop.SubAgentManager?.LiveLoop(threadId) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>
    /// What the saved transcript on <paramref name="threadId"/> says about <paramref name="toolCallId"/>: null
    /// while the call is still parked there (its last result is the deferred placeholder), otherwise the
    /// refusal. The transcript is what a rebuilt loop parks again, so it decides whether a wake can help.
    /// </summary>
    private async Task<ResolveToolCallOutcome?> SavedCallStateAsync(
        string threadId,
        string toolCallId,
        string result,
        bool isError,
        CancellationToken ct
    )
    {
        if (
            _ordinals.Store is not { } store
            || !threadId.StartsWith(_ordinals.ScopedThreadIdPrefix, StringComparison.Ordinal)
        )
        {
            return ResolveToolCallOutcome.NotFound;
        }

        var history = MessagePersistenceConverter.FromPersistedMessagesResilient(
            await store.LoadMessagesAsync(threadId, ct),
            cancellationToken: ct
        );
        var last = history
            .OfType<ToolCallResultMessage>()
            .LastOrDefault(r => string.Equals(r.ToolCallId, toolCallId, StringComparison.Ordinal));
        if (last is { IsDeferred: false } && EarlySettlePlaceholders.IsEarlySettleResult(last.Result))
        {
            // Settled early, so the question is still open: the rebuilt loop redirects the answer into
            // the conversation. Once one answer went in that way, a repeat must not wake it again.
            return RedirectedAnswer(history, toolCallId) is not { } redirected ? null
                : !isError && redirected.Contains("\n<answer>\n" + result + "\n</answer>\n", StringComparison.Ordinal)
                    ? ResolveToolCallOutcome.Duplicate
                : ResolveToolCallOutcome.Conflict;
        }

        return last switch
        {
            null => ResolveToolCallOutcome.NotFound,
            { IsDeferred: true } => null,
            _ when last.IsError == isError && string.Equals(last.Result, result, StringComparison.Ordinal) =>
                ResolveToolCallOutcome.Duplicate,
            _ => ResolveToolCallOutcome.Conflict,
        };
    }

    /// <summary>
    /// The text of the user turn that carried a late answer to the early-settled <paramref name="toolCallId"/>
    /// into the conversation, or null when none was injected yet.
    /// </summary>
    private static string? RedirectedAnswer(IEnumerable<IMessage> history, string toolCallId)
    {
        var marker = " tool-call-id=\"" + System.Security.SecurityElement.Escape(toolCallId) + "\">\n<request>\n";
        return history
            .OfType<TextMessage>()
            .Select(m => m.Text)
            .LastOrDefault(t => t.StartsWith('<') && t.Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>
    /// The live loop of the sub-agent on <paramref name="threadId"/> below this manager, rebuilt from its
    /// transcript (with every parent between) when a restart or an idle release left it without one.
    /// </summary>
    private async Task<MultiTurnAgentLoop?> WakeAsync(string threadId, int depth, CancellationToken ct)
    {
        if (
            depth <= 0
            || _ordinals.Store is not { } store
            || !threadId.StartsWith(_ordinals.ScopedThreadIdPrefix, StringComparison.Ordinal)
        )
        {
            return null;
        }

        var metadata = await store.LoadMetadataAsync(threadId, ct);
        if (SubAgentRecord.IsFromANewerBuild(metadata) || SubAgentRecord.Read(metadata) is not { } record)
        {
            return null;
        }

        if (!string.Equals(record.ParentThreadId, _parentAgent.ThreadId, StringComparison.Ordinal))
        {
            // Deeper: wake the parent first, whose rebuilt loop's own manager owns this one.
            if (string.IsNullOrEmpty(record.ParentThreadId))
            {
                return null;
            }

            var parent = await WakeAsync(record.ParentThreadId, depth - 1, ct);
            return parent?.SubAgentManager is { } nested ? await nested.WakeAsync(threadId, depth - 1, ct) : null;
        }

        if (!_agents.ContainsKey(record.AgentId))
        {
            _ = await TryRestoreFinishedAgentAsync(store, threadId, ct, admitInterrupted: true);
        }

        if (
            !_agents.TryGetValue(record.AgentId, out var state)
            || !string.Equals(state.Agent.ThreadId, threadId, StringComparison.Ordinal)
        )
        {
            return null;
        }

        lock (_spawnQueue)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0 || _quiesced, this);
            _messagesInFlight++;
        }

        try
        {
            while (true)
            {
                if (state.Agent is MultiTurnAgentLoop live && !state.HasDisposedAgentLoop)
                {
                    return live;
                }

                // The answer's run relays its result to the parent, as the parked run would have.
                var decision = state.BeginContinuation(notifyParentOnCompletion: true);
                if (decision.Mode == ContinuationMode.Inject)
                {
                    // Running on a loop installed since the check above: use that loop.
                    state.EndInjectLease();
                    return state.HasDisposedAgentLoop ? null : state.Agent as MultiTurnAgentLoop;
                }

                if (decision.Mode == ContinuationMode.AwaitRestart)
                {
                    await decision.RestartCompleted!.WaitAsync(ct);
                    continue;
                }

                state.ResetCompletionIfFinished();
                try
                {
                    await RestartRunAsync(state, message: null, ct);
                }
                finally
                {
                    state.EndRestart();
                }

                _logger.LogInformation(
                    "Rebuilt sub-agent {AgentId} from its transcript to resolve a parked call",
                    state.AgentId
                );
            }
        }
        finally
        {
            lock (_spawnQueue)
            {
                _messagesInFlight--;
            }
        }
    }

    // admitInterrupted also registers a sub-agent that was running, or stopped by host shutdown, when its
    // parent went away, as Stopped. Only TryResolveToolCallAsync asks for it: an answer is waiting for it.
    private async Task<bool> TryRestoreFinishedAgentAsync(
        IConversationStore store,
        string threadId,
        CancellationToken ct,
        bool admitInterrupted = false
    )
    {
        var metadata = await store.LoadMetadataAsync(threadId, ct);
        if (SubAgentRecord.IsFromANewerBuild(metadata))
        {
            _logger.LogWarning("Sub-agent record on {ChildThreadId} was written by a newer build; skipped", threadId);
            return false;
        }

        var record = SubAgentRecord.Read(metadata);

        // No record: spawned before records existed, or never finished. Another parent's: a sibling or
        // a descendant at another level, which that level's manager restores when its loop is rebuilt.
        if (
            record is null
            || !string.Equals(record.ParentThreadId, _parentAgent.ThreadId, StringComparison.Ordinal)
            || _agents.ContainsKey(record.AgentId)
        )
        {
            return false;
        }

        if (!string.Equals(ChildThreadId(record.AgentId), threadId, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Sub-agent record on {ChildThreadId} names agent {AgentId}, whose thread is elsewhere; skipped",
                threadId,
                record.AgentId
            );
            return false;
        }

        // Stopped is only ever set when the parent loop went away under a running child (host shutdown,
        // or a recreated parent), so it keeps the interrupted semantics of a child still running.
        var interrupted = !IsTerminal(record.Status) || record.Status == SubAgentStatus.Stopped;
        if (interrupted && !admitInterrupted)
        {
            _logger.LogInformation(
                "Sub-agent {AgentId} was {Status} ({FailureCode}) when its parent stopped; left unregistered",
                record.AgentId,
                record.Status,
                record.FailureCode
            );
            return false;
        }

        if (!_source.Templates.TryGetValue(record.TemplateName, out var template))
        {
            _logger.LogWarning(
                "Sub-agent {AgentId} was spawned from template {TemplateName}, which no longer exists; skipped",
                record.AgentId,
                record.TemplateName
            );
            return false;
        }

        var spawnCapability = ProjectSpawnCapability(
            template,
            record.AddTools,
            record.RemoveTools,
            record.ModelOverride
        );
        var grantedName = AdmitAgent(
            record.AgentId,
            record.Name ?? string.Empty,
            record.TemplateName,
            template,
            record.Role,
            record.Description
        );

        var placeholder = new ReleasedSubAgentLoop(threadId);
        var state = new SubAgentState
        {
            AgentId = record.AgentId,
            Lineage = new AgentLineage
            {
                RootThreadId = _ordinals.RootThreadId,
                ParentThreadId = _parentAgent.ThreadId,
                ParentRunId = record.ParentRunId,
                SpawningToolCallId = record.SpawningToolCallId,
                SubAgentId = record.AgentId,
            },
            TemplateName = record.TemplateName,
            Task = record.Task,
            Agent = placeholder,
            Template = template,
            ModelOverride = record.ModelOverride,
            ModelIntelligence = record.ModelIntelligence,
            AuthoritativeModelSelectionSource = record.AuthoritativeModelSelectionSource,
            EffectiveModelId = record.EffectiveModelId,
            EffectiveModelIntelligence = record.EffectiveModelIntelligence,
            ModelSelectionSource = record.ModelSelectionSource ?? "parent",
            AddTools = record.AddTools,
            RemoveTools = record.RemoveTools,
            SpawnCapability = spawnCapability,
            Name = string.IsNullOrWhiteSpace(grantedName) ? null : grantedName,
        };
        // A run the parent's shutdown cut short is Stopped by that shutdown, whatever its record last said.
        state.RestoreFinished(
            interrupted ? SubAgentStatus.Stopped : record.Status,
            interrupted ? record.TerminalAtUtc ?? DateTimeOffset.UtcNow : record.TerminalAtUtc,
            interrupted ? record.FailureCode ?? ShutdownFailureCode : record.FailureCode,
            record.LastResult,
            record.ErrorMessage
        );
        state.InstallReleasedAgent(placeholder);
        ObserveCompletionFaults(state);

        bool registered;
        lock (_spawnQueue)
        {
            registered = Volatile.Read(ref _disposeStarted) == 0 && !_quiesced && _agents.TryAdd(record.AgentId, state);
        }

        if (!registered)
        {
            WithdrawAgent(record.AgentId);
            ReleaseNameClaim(grantedName, record.AgentId);
            return false;
        }

        SyncCollaborationStatus(record.AgentId, ToCollaborationStatus(state.Status));
        _logger.LogDebug(
            "Restored finished sub-agent {AgentId} ({Status}); the next message to it rebuilds it",
            record.AgentId,
            record.Status
        );
        return true;
    }

    /// <summary>
    /// Releases one finished sub-agent for <see cref="ReleaseFinishedAgentsAsync"/>. It holds the restart
    /// claim throughout (<see cref="SubAgentState.TryBeginRelease"/>), so a message arriving meanwhile
    /// waits for it and then rebuilds the loop instead of injecting into one being disposed. The teardown
    /// mirrors <see cref="RestartRunAsync"/>'s, minus the replacement.
    /// </summary>
    private async Task<bool> TryReleaseAsync(SubAgentState state, MultiTurnAgentLoop loop, CancellationToken ct)
    {
        if (!state.TryBeginRelease())
        {
            return false;
        }

        try
        {
            // Read under the claim, so no new run can add work in between. A finished child should hold
            // no deferred call (the monitor keeps a child with one Running), but freeing one that did would
            // drop the call without a trace, so this does not rely on that. A loop with sub-agents of its
            // own keeps them: its rebuilt loop would start without them. So does one without a store: its
            // history lives only in the loop, and the rebuild would start from nothing.
            if (
                state.Store is null
                || !ReferenceEquals(state.Agent, loop)
                || await loop.HasLiveWorkAsync(ct)
                || loop.SubAgentManager is { IsEmpty: false }
            )
            {
                return false;
            }

            // From here on nothing is cancellable: a half-released agent would be neither usable nor freed.
            // Set before the dispose ends any viewer's stream, so the viewer waits for the rebuilt loop.
            state.SignalRestartStarting();

            try
            {
                await state.Cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // A failed restart left it disposed; it is already cancelled.
            }

            if (state.RunTask != null)
            {
                await AwaitBoundedTaskAsync(state.RunTask, $"RunTask for sub-agent {state.AgentId}", "idle release");
            }

            if (state.MonitorTask != null)
            {
                await AwaitBoundedTaskAsync(
                    state.MonitorTask,
                    $"MonitorTask for sub-agent {state.AgentId}",
                    "idle release"
                );
            }

            state.RunTask = null;
            state.MonitorTask = null;

            try
            {
                await loop.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Agent dispose failed during idle release for sub-agent {AgentId}",
                    state.AgentId
                );
            }

            if (AfterReleaseDisposeForTest is { } afterDispose)
            {
                await afterDispose(state);
            }

            // The registration must stop referencing the loop, or nothing is freed: a disposed loop still
            // holds its whole history.
            state.InstallReleasedAgent(new ReleasedSubAgentLoop(loop.ThreadId));

            var store = state.Store;
            state.Store = null;
            if (store is IAsyncDisposable disposableStore)
            {
                try
                {
                    await disposableStore.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Store dispose failed during idle release for sub-agent {AgentId}",
                        state.AgentId
                    );
                }
            }

            try
            {
                await state.DisposeOwnedProviderAgentAsync();
            }
            catch (Exception ex)
            {
                // Retained for a last attempt at manager disposal, as a failed restart does.
                if (state.OwnedProviderAgent is { } undisposed)
                {
                    _abandonedProviders.Add(undisposed);
                }

                _logger.LogWarning(
                    ex,
                    "Provider dispose failed during idle release for sub-agent {AgentId}; retained for cleanup at manager disposal",
                    state.AgentId
                );
            }

            state.SetOwnedProviderAgent(null);

            _logger.LogInformation(
                "Released idle sub-agent {AgentId}; the next message to it rebuilds it from its transcript",
                state.AgentId
            );
            return true;
        }
        finally
        {
            state.EndRestart();
        }
    }

    /// <summary>
    /// True when any live descendant in this manager's subtree — a direct child, or a further-nested
    /// descendant reached through a child's own <see cref="SubAgentManager"/> — has an unresolved
    /// <c>AskUserQuestion</c> parked. Used by <c>MultiTurnAgentPool.HasPendingAskUserQuestionAsync</c>
    /// (LmAgentInfra) to HARD-block a mode/provider switch (#246): recreating the primary agent disposes its ENTIRE
    /// live descendant tree, not just the primary's own deferred calls, so a switch could otherwise
    /// silently orphan a question the human hasn't answered yet just because it belongs to a child
    /// rather than the primary. Bounded to the CURRENT live tree — a snapshot of <see cref="_agents"/>
    /// keys taken at the start of the call; a descendant spawned or removed mid-traversal is simply not
    /// reflected. Recursion depth is naturally bounded because only a nested-root loop (e.g. a workflow
    /// controller) ever constructs its own <see cref="SubAgentManager"/> for its children — a plain
    /// Agent-spawned sub-agent never does (see <see cref="CreateSubAgentAsync"/>).
    /// </summary>
    public async Task<bool> HasPendingAskUserQuestionInDescendantsAsync(CancellationToken ct = default)
    {
        foreach (var agentId in _agents.Keys)
        {
            if (!TryGetAgent(agentId, out var agent) || agent is not MultiTurnAgentLoop loop)
            {
                continue;
            }

            IReadOnlyList<DeferredToolCallInfo> deferred;
            try
            {
                deferred = await loop.GetDeferredToolCallsAsync(ct);
            }
            catch (ObjectDisposedException)
            {
                // Released while idle (ReleaseFinishedAgentsAsync) after the read above. Only a child with
                // no deferred call is released, so there is no question here to find.
                continue;
            }

            if (
                deferred.Any(d =>
                    string.Equals(d.FunctionName, AskUserQuestionToolProvider.ToolName, StringComparison.Ordinal)
                )
            )
            {
                return true;
            }

            if (
                loop.SubAgentManager is { } childManager
                && await childManager.HasPendingAskUserQuestionInDescendantsAsync(ct)
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Actively persists a sub-agent's just-flipped status (#868: running as well as terminal) through
    /// its OWN <see cref="IConversationStore"/>, at the moment of transition, as its
    /// <see cref="SubAgentRecord"/>. This is the causal push:
    /// the child's own post-run metadata write (<c>MultiTurnAgentBase.UpdateMetadataAsync</c>) runs
    /// once per run, and a background sub-agent that never receives another message never writes
    /// again — so without this push, the exact terminal status/timestamp would only ever be known in
    /// memory. Uses
    /// <see cref="IConversationStore.UpdateMetadataAsync"/> so a concrete host integration (e.g. the
    /// sample's provenance-stamping store decorator) can layer its own metadata projection onto this
    /// touch exactly as it already does for the child's own writes; the manager itself stays
    /// completely unaware of any such projection — no second registry, just one extra write through
    /// the same per-child store the manager already holds.
    /// </summary>
    /// <param name="state">The sub-agent whose transition is being pushed.</param>
    /// <param name="lifecycleEpoch">
    /// The status transition this push describes. Checked before the write is issued AND again inside
    /// the store's own atomic update, because this now runs off the run-transition gate: a slow store
    /// can hold the call open long enough for a newer run to be admitted and write its own metadata,
    /// and a terminal stamp applied on top of that would describe a child that is running again.
    /// </param>
    private async Task PersistLifecycleStateAsync(SubAgentState state, long lifecycleEpoch)
    {
        if (state.Store is null || !state.IsCurrentLifecycleEpoch(lifecycleEpoch))
        {
            return;
        }

        try
        {
            var threadId = state.Agent.ThreadId;
            await state.Store.UpdateMetadataAsync(
                threadId,
                existing =>
                    // Re-read INSIDE the atomic section, not carried in from the pre-check above: the
                    // newer run's own write is serialized against this one by the store, so this is the
                    // only place that can see it. Superseded means hand back exactly what that run
                    // left, untouched. Otherwise the record (#868) is built here too, from the state
                    // this transition left, so a rebuilt parent can register this child again.
                    !state.IsCurrentLifecycleEpoch(lifecycleEpoch) && existing is not null
                        ? existing
                        : SubAgentRecord
                            .From(state, _parentAgent.ThreadId, GetChildCollaboration(state.AgentId)?.Context)
                            .WriteTo(
                                existing
                                    ?? new ThreadMetadata
                                    {
                                        ThreadId = threadId,
                                        LastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                    }
                            )
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist lifecycle state for sub-agent {AgentId}", state.AgentId);
        }
    }

    /// <summary>
    /// Observes faults on a completion the caller will not await (background path),
    /// so a faulted run never surfaces as an UnobservedTaskException during GC.
    /// </summary>
    private static void ObserveCompletionFaults(SubAgentState state)
    {
        _ = state.Completion.Task.ContinueWith(
            static t =>
            {
                _ = t.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <summary>
    /// Awaits a synchronous sub-agent run's completion. If the parent abandons the wait
    /// (its cancellation token fires), the sub-agent is cancelled too so it stops promptly
    /// and frees its concurrency slot instead of running on, orphaned.
    /// The wait has no independent timeout ceiling: it is bounded only by the caller's
    /// <paramref name="ct"/> (the parent turn's lifetime), while runaway sub-agent runs are
    /// independently bounded by the template's MaxTurnsPerRun.
    /// </summary>
    private static async Task<string> AwaitCompletionAsync(SubAgentState state, CancellationToken ct)
    {
        try
        {
            return await state.Completion.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try
            {
                await state.Cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The sub-agent was already torn down (e.g. concurrent disposal); nothing to cancel.
            }

            throw;
        }
    }

    /// <summary>
    /// Completes with the first input queued on the OWNING agent that <paramref name="wakes"/> accepts,
    /// leaving it queued for the run loop to act on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The wait tools block inside a turn, so while one is blocked the owning agent cannot start the
    /// next turn and nothing it has been sent is looked at. That is the whole of bug 6 on this side:
    /// a person typing while <c>WaitForAgents</c> was blocked was queued behind a wait that could run
    /// for minutes, or forever when no timeout was passed. The wait needs a third racer beside the
    /// completion tasks and the collaboration ledger, and it is this - the input the agent is already
    /// holding.
    /// </para>
    /// <para>
    /// Exposed here rather than reached for directly because a provider holds this manager and nothing
    /// else; the parent is this class's own collaborator. An agent that is not a
    /// <see cref="MultiTurnAgentBase"/> has no input queue to peek, so the race simply never resolves
    /// from this side and the wait behaves exactly as it did before.
    /// </para>
    /// </remarks>
    /// <param name="wakes">Decides which queued input is worth ending a wait for.</param>
    /// <param name="ct">Cancels the waiting, not the input.</param>
    internal Task<QueuedInput> WaitForOwnerInputAsync(Func<QueuedInput, bool> wakes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wakes);

        return _parentAgent is MultiTurnAgentBase owner ? owner.WaitForMatchingInputAsync(wakes, ct) : NeverAsync(ct);

        static async Task<QueuedInput> NeverAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException(ct);
        }
    }

    private async Task SendToParentAsync(SubAgentState state, string text, FinalReportCompletionGate? reportGate)
    {
        try
        {
            // Deliver the completion as a typed notification, not a plain user turn: the parent LLM
            // reads it as an async response to the sub-agent spawn, and the UI renders a pill. The raw
            // <sub-agent …> block stays in Detail so downstream parsers (e.g. LmWorkflow) still find it.
            var notification = NotifyMessage.Create(
                NotifyKinds.SubAgentCompletion,
                detail: text,
                sourceToolName: "Agent",
                sourceToolCallId: state.AgentId,
                label: state.Name ?? state.TemplateName
            );
            if (reportGate is not null && _parentAgent is MultiTurnAgentBase parent)
            {
                _ = await parent.SendAsync(new UserInput([notification]) { FinalReportOperation = reportGate });
            }
            else
            {
                if (reportGate is not null)
                {
                    throw new InvalidOperationException("A gated completion requires a provenance-aware parent.");
                }

                _ = await _parentAgent.SendAsync([notification]);
            }
        }
        catch (Exception ex)
        {
            state.SendToParentFailed = true;
            state.SendToParentError = ex.Message;
            reportGate?.Fail();
            _logger.LogError(ex, "Failed to send sub-agent result to parent");
        }
    }

    /// <summary>
    /// Creates a lightweight turn summary from a message for the peek buffer.
    /// Returns null for internal/control messages that should be skipped.
    /// </summary>
    /// <summary>
    /// Maps a descendant's <see cref="UsageMessage"/> into a <see cref="UsageRecord"/> for the root
    /// ledger via the shared <see cref="UsageRecordMapper"/>. The model is the sub-agent's effective model
    /// captured at creation (<see cref="SubAgentState.EffectiveModelId"/> — the final resolved model after
    /// override/template/parent inheritance AND the characteristics path; without it a split-model sub-agent's
    /// spend would be mis-attributed to the parent model), falling back to the parent model only when creation
    /// recorded none. The <c>RootConversationId</c> placeholder is re-stamped to the ledger's root by
    /// <see cref="UsageLedger.RecordUsage"/>.
    /// </summary>
    private UsageRecord BuildDescendantUsageRecord(UsageMessage message, SubAgentState state) =>
        UsageRecordMapper.FromUsageMessage(
            message,
            // Use the sub-agent's OWN-loop thread id (not the bare agent id) so the relayed record shares
            // one canonical ProviderAttemptId with the sub-agent's own-loop usage capture, which keys under
            // this same thread id. Two id-spaces for one provider call would be a cross-conversation dedup
            // landmine (#196, BUG 3).
            ChildThreadId(state.AgentId),
            UsageExecutionKind.SubAgent,
            state.EffectiveModelId ?? _parentModelId
        );

    /// <summary>
    /// The transcript thread id of one of THIS manager's children. Centralized so the child loop
    /// construction, the child store, the ownership stamp, and the descendant usage relay all stamp the
    /// SAME id, keeping one canonical <see cref="UsageRecord.ProviderAttemptId"/> per provider call across
    /// the own-loop and relay paths.
    /// </summary>
    private string ChildThreadId(string agentId) => SubAgentThreadId(_parentAgent.ThreadId, agentId);

    /// <summary>
    /// The transcript thread id of sub-agent <paramref name="agentId"/> spawned from the agent whose thread
    /// is <paramref name="parentThreadId"/> — <c>subagent-{scope}-{agentId}</c>, the scope being the root
    /// conversation's digest (#705). See <see cref="SubAgentThreadIds.For"/>.
    /// </summary>
    internal static string SubAgentThreadId(string? parentThreadId, string agentId) =>
        SubAgentThreadIds.For(parentThreadId, agentId);

    private static SubAgentTurnSummary? CreateTurnSummary(IMessage msg)
    {
        return msg switch
        {
            TextMessage tm when tm.Role == Role.Assistant && !tm.IsThinking => new SubAgentTurnSummary
            {
                MessageType = "text",
                TextPreview = Truncate(tm.Text, 100),
            },
            ToolCallMessage tc => new SubAgentTurnSummary
            {
                MessageType = "tool_call",
                ToolName = tc.FunctionName,
                ToolArgsPreview = Truncate(tc.FunctionArgs, 80),
            },
            ToolCallResultMessage tcr => new SubAgentTurnSummary
            {
                MessageType = "tool_result",
                ToolName = tcr.ToolName,
                TextPreview = Truncate(tcr.Result, 100),
            },
            _ => null,
        };
    }

    private static string? Truncate(string? text, int maxLength)
    {
        return text == null ? null
            : text.Length <= maxLength ? text
            : text[..maxLength] + "...";
    }

    /// <summary>
    /// Adapts non-generic ILogger to ILogger&lt;MultiTurnAgentLoop&gt;
    /// so the sub-agent loop receives a properly typed logger.
    /// </summary>
    private sealed class SubAgentLoopLoggerAdapter(ILogger inner) : ILogger<MultiTurnAgentLoop>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return inner.BeginScope(state);
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return inner.IsEnabled(logLevel);
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
