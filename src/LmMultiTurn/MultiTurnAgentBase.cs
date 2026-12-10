using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmCore.Utils;
using AchieveAi.LmDotnetTools.LmLifecycle;
using AchieveAi.LmDotnetTools.LmLifecycle.Payloads;
using AchieveAi.LmDotnetTools.LmMultiTurn.Delivery;
using AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.UsageAccounting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AchieveAi.LmDotnetTools.LmMultiTurn;

/// <summary>
/// Abstract base class for multi-turn agents providing common infrastructure for
/// channel management, subscription handling, and lifecycle management.
/// </summary>
public abstract class MultiTurnAgentBase : IMultiTurnAgent, IAcceptanceReportingAgent, IStartupReadinessAgent
{
    #region Fields

    /// <summary>
    /// Per-turn output-budget floor applied when a loop is constructed without an explicit
    /// <see cref="GenerateReplyOptions.MaxToken"/>. Chosen to match the main agent's own budget so
    /// sub-agents and workflow-controller loops get the same headroom instead of the provider's raw
    /// 4096 default, which truncates tool-call argument JSON at <c>stop_reason=max_tokens</c>. Filling a
    /// null budget only; any explicit MaxToken (including a smaller one) is preserved.
    /// </summary>
    internal const int DefaultMaxTokenFloor = 8192;

    private readonly int _outputChannelCapacity;
    private readonly int _inputChannelCapacity;

    // Channels - _inputChannel is recreatable to support restart
    private Channel<QueuedInput> _inputChannel;
    private readonly object _channelLock = new();
    private readonly ConcurrentDictionary<string, Subscriber> _outputSubscribers = new();

    // Replay buffer for the in-flight run. A client that reconnects mid-run (after switching
    // conversations or refreshing the page) re-subscribes via SubscribeAsync; without replay it
    // would only see messages published AFTER re-subscribing, so the visible stream froze. We
    // buffer the current run's published messages (from its RunAssignmentMessage until its
    // RunCompletedMessage) and replay them to a joining subscriber. `_replayLock` guards
    // register-subscriber + buffer-snapshot (SubscribeAsync) atomically against the buffer-append +
    // subscriber-snapshot (PublishToAllAsync), so a message published concurrently with a subscribe
    // reaches that subscriber EXACTLY once (replay XOR live) — this holds even if publishes overlap
    // (e.g. parallel tool-call results). Relative ordering of concurrently-published messages is not
    // guaranteed (the channel writes happen outside the lock), exactly as before this change.
    private readonly object _replayLock = new();
    private readonly ReplayState _defaultReplay = new();
    private readonly ReplayState _joinedReplay = new();

    // Each shape has its own bounded replay, so raw and canonical copies never mix.
    private sealed class ReplayState
    {
        public List<IMessage> Buffer { get; } = [];
        public bool RunActive { get; set; }
        public bool Truncated { get; set; }
        public long Bytes { get; set; }
        public string? RunId { get; set; }
        public string? GenerationId { get; set; }
    }

    // Replay is bounded by BOTH a message count and an estimated byte budget: a long tool/reasoning
    // turn can stay under the count cap while still retaining large per-message payloads (text, tool
    // args/results), and multiple live conversations multiply that. Whichever cap trips first stops
    // buffering — the run keeps streaming live; only a mid-run reconnect's replay is truncated.
    private readonly int _maxReplayBufferSize;
    private readonly long _maxReplayBufferBytes;

    // State
    private string? _currentRunId;
    private string? _latestRunId;
    private readonly object _stateLock = new();
    private readonly object _historyLock = new();

    // Signalled when input a run would actually act on is queued. Guarded by _stateLock, which is also
    // what re-arms it in TryDrainInputs. See WaitForRealInputAsync.
    private TaskCompletionSource _realInputSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The real input that is queued and not yet drained, oldest first, and an EDGE signal that fires
    // once per arrival. _realInputSignal above is LEVEL-triggered: it stays set until the next drain,
    // which is exactly right for "should the loop stop idling" and exactly wrong for a waiter that
    // must ignore some arrivals — it would observe the same completed task forever and spin. These two
    // answer the other question: WHAT arrived, and HAS ANYTHING arrived SINCE I last looked. Both are
    // guarded by _stateLock, and the arrival source is swapped before the old one is completed, so a
    // waiter that captured it under the same lock as its scan cannot miss the next write.
    private readonly List<QueuedInput> _pendingRealInputs = [];

    // Real input a drain took before its writer recorded it. A write lands on the channel and is only
    // then recorded, so the loop can drain it in between; the drain finds nothing to retire, and the
    // record made afterwards would stay in _pendingRealInputs for good. The record step consumes the
    // note instead. Every successful write records exactly once, so no note outlives its input.
    // Guarded by _stateLock.
    private readonly HashSet<QueuedInput> _drainedBeforeRecorded = new(ReferenceEqualityComparer.Instance);
    private TaskCompletionSource _inputArrival = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Lifecycle
    private Task? _runTask;
    private CancellationTokenSource? _internalCts;
    private ToolOutputSpillOptions? _toolOutputSpill;
    private TaskCompletionSource? _startupReady;

    // Cancelled once, at disposal. Distinct from _internalCts, which is recreated by every
    // RunAsync and cancelled by every StopAsync: work that belongs to the agent rather than to one
    // incarnation of its loop — an internal enqueue that must not be abandoned because whichever
    // caller happened to trigger it cancelled its own token — hangs off this instead.
    private readonly CancellationTokenSource _lifetimeCts = new();

    // Set once history has been (attempted to be) recovered from the store, so RunAsync's
    // startup recovery and any explicit RecoverAsync call never double-restore (RestoreHistory
    // appends). Guards the "recover persisted history on (re)create" path used by the agent pool.
    private bool _historyRecovered;
    private bool _usageHydrated;

    // Serialized/coalesced durable-usage writer, created lazily once both a ledger and store exist. Both
    // the primary loop's own usage and every descendant relay route through it, so writes never interleave
    // and run completion / disposal can await a final flush (#196).
    private UsagePersistenceWriter? _usageWriter;
    private readonly object _usageWriterLock = new();
    private long _lastDurableUsageRevision;
    private ConversationUsageAggregate? _aggregateOnlyUsage;

    // Terminal completeness stamped on the persisted usage aggregate (#196). InProgress while the loop is
    // live; advanced to Complete on a clean terminal flush, or Partial when the run faulted so some incurred
    // usage may not have been captured. Guarded by _usageWriterLock; the writer delegate reads it at write
    // time so the terminal flush persists the terminal state. Merged monotonically by
    // ConversationUsageProjection.MaxCompleteness, so a stale InProgress write can never regress it.
    private UsageCompleteness _usageCompleteness = UsageCompleteness.InProgress;

    // Row saves AddToHistory has issued that have not finished. Run completion waits for those already
    // issued, so a reader acting on the completion finds the run's transcript in the store. Locked on itself.
    private readonly HashSet<Task> _issuedSaves = [];

    // The last row save PersistMessageAsync issued; each one starts only once this has finished, so the
    // store receives a thread's rows in history order even when a slow save outlives a run. Guarded by
    // _issuedSaves.
    private Task _lastRowSave = Task.CompletedTask;

    // How many unfinished saves TrackIssuedSave has recorded. A join over them ends only once a whole round
    // of it saw no save issued meanwhile, so a wait that shares an older join still covers the rows issued
    // since that join began. Guarded by _issuedSaves.
    private long _issuedSaveCount;

    // The one join over issued saves still running, or null. Every wait for issued saves shares it rather
    // than starting its own: each join holds a continuation on every save it covers, so with a store that
    // never answers a join per wait added one more for every stop and restart (#1039). Guarded by
    // _issuedSaves.
    private Task? _issuedJoin;

    // How many rounds the issued-save join has started. Test seam only.
    private int _issuedJoinRounds;

    // A wait for issued saves that ran out of budget, kept until it finishes. Every row issued since is
    // saved behind it, so waiting again while it is unfinished cannot succeed sooner.
    private Task? _expiredSaveWait;

    // True while a TranscriptSettledMessage is owed: a wait ran out, and its join finished with rows still
    // waiting to be saved (a compaction saver keeps a refused row queued). Paid when the last waiting row is
    // saved (#1033); until then those rows are asked for every BacklogRetryInterval. Guarded by _issuedSaves.
    private bool _settledNoticeOwed;

    // Counts the stretches a notice is owed, so a retry loop left over from a notice already paid stops rather
    // than run alongside the next one's. Guarded by _issuedSaves.
    private long _settlementEpisode;

    // Backs MaxUnsavedRows.
    private int _maxUnsavedRows = DefaultMaxUnsavedRows;

    // True from the send that found MaxUnsavedRows rows unsaved until the last unsaved row is saved: new input
    // is refused for that whole stretch, not just while the count is at the limit, so the store catches up
    // before more is accepted (#1038). Guarded by _issuedSaves.
    private bool _storeBacklogged;

    // Counts backlog episodes, so a retry loop left over from an episode that ended stops rather than run
    // alongside the next one's. Guarded by _issuedSaves.
    private long _backlogEpisode;
    private volatile bool _isDisposed;

    // The single teardown every DisposeAsync caller awaits. Assigned under _replayLock together with
    // _isDisposed, so disposal is both idempotent AND awaitable: a second caller can never return
    // "disposed" while the first teardown is still mid-flight.
    private Task? _disposeTask;

    // Set once run-ledger reconciliation has run for this process instance, so RunAsync never
    // re-reconciles on an explicit restart within the same process (only a genuine new process
    // start should treat prior Queued/InProgress rows as dangling).
    private bool _runLedgerReconciled;

    // Receipt ids THIS instance durably accepted while its run-ledger reconciliation was still
    // pending; null once reconciliation has finished. The pool starts RunAsync in the background and
    // hands the agent straight to the send path, so a new thread's first input can be recorded
    // before reconciliation reads the accepted-input records. Such an input is in this instance's
    // own channel, about to run, so it is not a restart orphan. Guarded by _ownAcceptsLock.
    private HashSet<string>? _acceptedBeforeReconcile = new(StringComparer.Ordinal);
    private readonly object _ownAcceptsLock = new();

    // The same once-per-process guard for lifecycle runs, kept separate because lifecycle
    // persistence and run-ledger persistence are configured independently.
    private bool _lifecycleReconciled;

    #endregion

    #region Protected Properties

    /// <summary>
    /// Logger for this agent instance.
    /// </summary>
    protected ILogger Logger { get; }

    /// <summary>
    /// The system prompt for the agent. Fixed for the agent's life unless a derived loop replaces the
    /// whole mode/model-dependent configuration through <see cref="ApplyReconfiguredConfiguration"/>.
    /// </summary>
    protected string? SystemPrompt { get; private set; }

    /// <summary>
    /// The composed system prompt, for tests. Internal rather than public: the prompt is an
    /// implementation detail of the loop, but the identity preamble is a behaviour worth pinning, and
    /// asserting it through a mocked provider's captured request would test the mock's plumbing rather
    /// than the composition.
    /// </summary>
    internal string? SystemPromptForTests => SystemPrompt;

    /// <summary>How many output subscribers are registered: lets a test wait until a viewer is attached.</summary>
    internal int SubscriberCountForTests => _outputSubscribers.Count;

    /// <summary>
    /// Runs on the writer's thread after real input has landed on the channel and before it is
    /// recorded as queued, so a test can let the loop drain it first.
    /// </summary>
    internal Action<QueuedInput>? BeforeRecordingRealInputForTest { get; set; }

    /// <summary>
    /// The maximum turns per run.
    /// </summary>
    protected int MaxTurnsPerRun { get; }

    /// <summary>
    /// Cancelled when the agent is disposed, and at no other time.
    /// </summary>
    /// <remarks>
    /// For internal work whose lifetime is the agent's, not one caller's and not one run's: an
    /// enqueue the loop owes itself must not be abandoned because the arbitrary thread that
    /// triggered it — a webhook handler, a UI callback — cancelled the token it happened to pass
    /// in. Stays valid after disposal has cancelled it: an already-cancelled token is exactly what
    /// such work should see — which is also why it is captured at construction rather than read
    /// from the source on demand: a disposed source refuses to hand out its token, while the token
    /// itself keeps working and correctly reports cancellation.
    /// </remarks>
    protected CancellationToken LifetimeToken { get; }

    /// <summary>
    /// The default options for generating replies. Fixed for the agent's life unless a derived loop
    /// replaces the whole mode/model-dependent configuration through
    /// <see cref="ApplyReconfiguredConfiguration"/>.
    /// </summary>
    protected GenerateReplyOptions DefaultOptions { get; private set; }

    /// <summary>
    /// The conversation history. Access via AddToHistory and GetHistorySnapshot for thread safety.
    /// </summary>
    private List<IMessage> ConversationHistory { get; } = [];

    /// <summary>
    /// Pending injections queue.
    /// </summary>
    protected ConcurrentQueue<(UserInput Input, RunAssignment Assignment)> PendingInjections { get; } = new();

    /// <summary>
    /// The messages from the current input being processed.
    /// Available during ExecuteAgenticLoopAsync execution.
    /// Returns empty list when not processing an input.
    /// </summary>
    protected IReadOnlyList<IMessage> CurrentInputMessages { get; private set; } = [];

    /// <summary>
    /// Optional persistence store for conversation state.
    /// </summary>
    protected IConversationStore? Store { get; }

    /// <summary>
    /// Conversation-wide usage ledger (#196). Set by a derived loop when usage accounting is enabled; it
    /// is shared with the loop's <c>SubAgentManager</c> so the primary loop's own usage and every
    /// descendant's usage accumulate into one root total. Null disables usage accounting.
    /// </summary>
    protected UsageLedger? UsageLedger { get; set; }

    /// <summary>
    /// Non-null only when the constructor's <c>persistRunLedger</c> flag is set, in which case
    /// <see cref="Store"/> is guaranteed to also implement this interface. All run-ledger
    /// durability (atomic mint+queue write, InProgress/terminal transitions, injected-input
    /// folding, and restart reconciliation) is gated on this being non-null, so it — not a
    /// separate bool — is the single source of truth for whether run-ledger persistence is on.
    /// </summary>
    protected IRunLedgerStore? RunLedgerStore { get; }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Reported to from the two send methods below and nowhere else, because those two are where an
    /// accept's receipt id is minted on the public send path — so every accept that arrives that way
    /// is covered by construction, including the ones that reach a pooled agent from inside this
    /// assembly and could never call a host's pool directly (a sub-agent relaying a descendant's
    /// question to its parent, a sub-agent completion notification, a peer's collaboration message).
    /// A derived loop's internal raw enqueues bypass both mint sites and this observer: the loop wake
    /// sentinel (inert — empty payload, no run content, nothing to record) and the trigger notify (a
    /// real turn, and so genuinely unobserved, but unreachable in this repository's host — it is
    /// gated behind trigger options that only test mode supplies here, and #161 tracks enabling it. A
    /// host outside this repository that enables triggers DOES reach it, and its notify turns are not
    /// covered by this observer).
    /// </para>
    /// <para>
    /// A throwing observer FAILS THE SEND. It is reported to after the durable accepted-input write
    /// and before the channel write, so a throw leaves nothing enqueued and no acceptance recorded
    /// anywhere — the caller gets an error for a turn that genuinely was not taken. Swallowing here
    /// would produce the opposite and much worse outcome: the input sitting in the channel with the
    /// host believing the agent idle, which is the released-with-work-queued case this whole
    /// mechanism exists to prevent.
    /// </para>
    /// </remarks>
    public IInputAcceptanceObserver? InputAcceptanceObserver { get; set; }

    /// <summary>
    /// What the host wired up for lifecycle observation and tool approval.
    /// <see cref="MultiTurnLifecycleServices.Disabled"/> when the host wired up nothing.
    /// </summary>
    /// <remarks>
    /// Subclasses read this to publish the events only they can produce — a provider loop's
    /// per-turn usage, a sandbox-backed loop's session creation — and to derive a spawned
    /// agent's bundle with <c>with { Lineage = ... }</c>.
    /// </remarks>
    protected MultiTurnLifecycleServices LifecycleServices { get; private set; }

    /// <summary>
    /// Owns this thread's run and turn lifecycle: which run is in flight, which caller ends it,
    /// and the events that go out when one starts, turns, or completes.
    /// </summary>
    /// <remarks>
    /// Inert unless the constructor received a bundle that enables something, so subclasses can
    /// call it unconditionally.
    /// </remarks>
    protected RunTurnLifecycleFinalizer Lifecycle { get; }

    /// <summary>
    /// Grace period the deferred-fallback in <see cref="ExecuteRunAsync"/> waits
    /// for additional channel activity before firing on a completion that has no
    /// receipt-correlated assignment. Override in tests to keep them fast.
    /// </summary>
    protected virtual TimeSpan FallbackGracePeriod => TimeSpan.FromSeconds(2);

    #endregion

    #region Public Properties

    /// <inheritdoc />
    public string? CurrentRunId
    {
        get
        {
            lock (_stateLock)
            {
                return _currentRunId;
            }
        }
    }

    /// <inheritdoc />
    public string ThreadId { get; }

    /// <summary>
    /// Size bound applied to every tool result on its way into history — the loop's own tool
    /// executions and their error results, deferred resolutions, and results a provider streams
    /// back for tools it ran itself (Anthropic <c>web_search</c>, code execution, ...). Whatever
    /// produced the result, the copy that is stored and replayed to the provider is at most
    /// <see cref="ToolResultLimits.MaxResultBytes"/> UTF-8 bytes, ends with the truncation marker
    /// and is flagged <see cref="ToolCallResultMessage.IsTruncated"/> when it had to be cut (#694).
    /// Defaults to <see cref="ToolResultLimits.Default"/>; set at construction:
    /// <c>new MultiTurnAgentLoop(...) { ToolResultLimits = new() { MaxResultBytes = ... } }</c>.
    /// </summary>
    public ToolResultLimits ToolResultLimits { get; init; } = ToolResultLimits.Default;

    /// <summary>
    /// Saves oversized tool output where the model can read it and keeps only a preview in history
    /// (#930 item 2). Null, the default, means there is nowhere to save and
    /// <see cref="ToolResultLimits"/> is the only bound. Sub-agents use the same store as their parent.
    /// A reconfiguration replaces it.
    /// </summary>
    public ToolOutputSpillOptions? ToolOutputSpill
    {
        get => _toolOutputSpill;
        init => _toolOutputSpill = value;
    }

    /// <inheritdoc />
    public bool IsRunning => _runTask != null && !_runTask.IsCompleted;

    /// <summary>
    /// The most recent run id observed (current or last completed). Available to
    /// subclasses overriding metadata persistence — for example, recording a
    /// provider session id alongside the run it belongs to.
    /// </summary>
    protected string? LatestRunId
    {
        get
        {
            lock (_stateLock)
            {
                return _latestRunId;
            }
        }
    }

    #endregion

    #region Constructor

    /// <summary>
    /// Creates a new MultiTurnAgentBase.
    /// </summary>
    /// <param name="threadId">Unique identifier for this conversation thread</param>
    /// <param name="systemPrompt">System prompt for the agent (persists across all runs)</param>
    /// <param name="defaultOptions">Default GenerateReplyOptions template</param>
    /// <param name="maxTurnsPerRun">Maximum turns per run (default: 50)</param>
    /// <param name="inputChannelCapacity">Capacity of the input queue (default: 100)</param>
    /// <param name="outputChannelCapacity">Capacity per subscriber output channel (default: 1000)</param>
    /// <param name="store">Optional persistence store for conversation state</param>
    /// <param name="logger">Optional logger</param>
    /// <param name="maxReplayBufferSize">Max messages buffered for mid-run reconnect replay (default: 10,000).</param>
    /// <param name="maxReplayBufferBytes">Max estimated bytes buffered for mid-run reconnect replay (default: 8 MiB).</param>
    /// <param name="persistRunLedger">
    /// When true, durably tracks run status and pre-run input acceptance via <paramref name="store"/>
    /// (which must then also implement <see cref="IRunLedgerStore"/>) — enables
    /// <see cref="TrySendAsync(UserInput, CancellationToken)"/>
    /// and restart reconciliation. Default false preserves existing in-memory-only behavior.
    /// </param>
    /// <param name="lifecycleServices">
    /// Lifecycle observation and tool approval for this agent. Omit — or pass
    /// <see cref="MultiTurnLifecycleServices.Disabled"/> — and the loop behaves exactly as it did
    /// before lifecycle hooks existed: nothing is published, nothing extra is persisted, and no
    /// tool call is gated.
    /// </param>
    protected MultiTurnAgentBase(
        string threadId,
        string? systemPrompt = null,
        GenerateReplyOptions? defaultOptions = null,
        int maxTurnsPerRun = 50,
        int inputChannelCapacity = 100,
        int outputChannelCapacity = 1000,
        IConversationStore? store = null,
        ILogger? logger = null,
        int maxReplayBufferSize = 10_000,
        long maxReplayBufferBytes = 8L * 1024 * 1024,
        bool persistRunLedger = false,
        MultiTurnLifecycleServices? lifecycleServices = null
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);

        LifetimeToken = _lifetimeCts.Token;
        ThreadId = threadId;
        SystemPrompt = systemPrompt;
        MaxTurnsPerRun = maxTurnsPerRun;
        _inputChannelCapacity = inputChannelCapacity;
        _outputChannelCapacity = outputChannelCapacity;
        _maxReplayBufferSize = maxReplayBufferSize;
        _maxReplayBufferBytes = maxReplayBufferBytes;

        DefaultOptions = WithOutputBudgetFloor(defaultOptions);
        Store = store;
        Logger = logger ?? NullLogger.Instance;

        if (persistRunLedger)
        {
            RunLedgerStore =
                store as IRunLedgerStore
                ?? throw new ArgumentException(
                    $"{nameof(persistRunLedger)} is true but {nameof(store)} is null or does not implement {nameof(IRunLedgerStore)}.",
                    nameof(store)
                );
        }

        LifecycleServices = lifecycleServices ?? MultiTurnLifecycleServices.Disabled;

        // The conversation store doubles as the lifecycle store when it can, but only for a host
        // that actually asked for lifecycle — persisting to SQLite must not by itself start writing
        // run_lifecycle rows.
        Lifecycle = new RunTurnLifecycleFinalizer(threadId, LifecycleServices, store as IRunLifecycleStore, Logger);

        // Create initial channel
        _inputChannel = CreateInputChannel();
    }

    /// <summary>
    /// Fills a null per-turn output budget with <see cref="DefaultMaxTokenFloor"/>.
    /// </summary>
    /// <remarks>
    /// When no MaxToken is configured, the provider falls back to its raw 4096 default
    /// (AnthropicRequest: MaxTokens = options?.MaxToken ?? 4096). A single turn that emits a real file
    /// body (Write.content) or script (Bash.command) as a tool_use argument then exhausts that budget:
    /// the provider stops with stop_reason=max_tokens and truncates the streaming tool-call JSON
    /// mid-string, so the loop executes corrupt args. The main agent already dodges this by setting
    /// MaxToken explicitly (8192); sub-agents and the workflow-controller loop are built with options
    /// carrying only a model id, so they inherited the 4096 ceiling and their Write/Bash calls
    /// consistently failed. Filling ONLY a null MaxToken is non-breaking: any explicit budget (including
    /// the main agent's) is preserved, and it never touches ModelId (empty ModelId still lets the
    /// provider pick its default model — this sets budget only, never clobbers model selection).
    /// <para>
    /// Shared by the constructor and <see cref="ApplyReconfiguredConfiguration"/>, so a reconfigured
    /// agent gets exactly the budget floor a newly constructed one would.
    /// </para>
    /// </remarks>
    private protected static GenerateReplyOptions WithOutputBudgetFloor(GenerateReplyOptions? defaultOptions)
    {
        var baseOptions = defaultOptions ?? new GenerateReplyOptions();
        return baseOptions.MaxToken is null ? baseOptions with { MaxToken = DefaultMaxTokenFloor } : baseOptions;
    }

    /// <summary>
    /// Replaces the mode/model-dependent configuration the base class owns, for a derived loop that
    /// supports in-place reconfiguration (<see cref="IReconfigurableAgent"/>).
    /// </summary>
    /// <param name="systemPrompt">The fully composed prompt, exactly as the constructor would have stored it.</param>
    /// <param name="defaultOptions">The new per-turn options template; the output-budget floor is applied here.</param>
    /// <param name="toolOutputSpill">How the new mode saves oversized tool output, or null for nowhere to save.</param>
    /// <remarks>
    /// Assignment only, and deliberately so: the caller has already built every part that can fail, and
    /// nothing on this path is allowed to throw and leave the agent half-switched. The lifecycle bundle's
    /// model id is restamped too, because it describes the model this loop sends with, and it is read
    /// back both here (the per-generation context observation) and inside the run-lifecycle finalizer
    /// (the <c>run_started</c> payload) — which keeps its own copy, hence the second assignment. The
    /// <see cref="MultiTurnLifecycleServices.Disabled"/> singleton is left alone: copying it would break
    /// the reference checks that keep a lifecycle-free agent allocation-free.
    /// </remarks>
    private protected void ApplyReconfiguredConfiguration(
        string? systemPrompt,
        GenerateReplyOptions? defaultOptions,
        ToolOutputSpillOptions? toolOutputSpill
    )
    {
        SystemPrompt = systemPrompt;
        _toolOutputSpill = toolOutputSpill;
        DefaultOptions = WithOutputBudgetFloor(defaultOptions);
        if (!ReferenceEquals(LifecycleServices, MultiTurnLifecycleServices.Disabled))
        {
            LifecycleServices = LifecycleServices with { ModelId = DefaultOptions.ModelId };
        }

        Lifecycle.ModelId = DefaultOptions.ModelId;
    }

    /// <summary>
    /// Creates a new input channel with the configured capacity.
    /// </summary>
    private Channel<QueuedInput> CreateInputChannel()
    {
        return Channel.CreateBounded<QueuedInput>(
            new BoundedChannelOptions(_inputChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            }
        );
    }

    /// <summary>
    /// Ensures the input channel exists and is usable. Recreates if completed/closed.
    /// </summary>
    private void EnsureChannelExists()
    {
        lock (_channelLock)
        {
            if (_inputChannel.Reader.Completion.IsCompleted)
            {
                Logger.LogDebug("Recreating input channel (previous was completed)");
                _inputChannel = CreateInputChannel();
            }
        }
    }

    #endregion

    #region Conversation History Thread-Safe Access

    /// <summary>
    /// Appends a sandbox notice (<see cref="NotifyKinds.ContextDiscovery"/> or
    /// <see cref="NotifyKinds.BackgroundTask"/>) to the active run's history without queueing input. Only a loop whose
    /// provider reads this history on its next call may expose it as <see cref="IContextNotificationSink"/>;
    /// a CLI-backed loop keeps its own session history, so the model would never see the append.
    /// </summary>
    protected async ValueTask<bool> AppendContextToActiveRunAsync(NotifyMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ct.ThrowIfCancellationRequested();
        // Sandbox facts for the run already in flight: discovered context, and a running sub-agent's ended
        // background task. Other kinds expect to be answered, so they go through the input channel instead.
        if (message.NotifyKind is not (NotifyKinds.ContextDiscovery or NotifyKinds.BackgroundTask))
        {
            return false;
        }
        string runId;
        lock (_stateLock)
        {
            if (_currentRunId is null)
            {
                return false;
            }
            runId = _currentRunId;
        }
        // An explicit run id keeps a concurrent completion from attributing this to another run.
        // This never touches the input channel, even if the run finishes during publication.
        AddToHistory(message, runId);
        await PublishToAllAsync(message, ct);
        Logger.LogDebug("Context appended without input: thread {ThreadId}, run {RunId}", ThreadId, runId);
        return true;
    }

    /// <summary>
    /// Adds a message to the conversation history in a thread-safe manner.
    /// If a persistence store is configured, the message is also persisted (fire-and-forget).
    /// </summary>
    /// <param name="message">The message to add</param>
    protected void AddToHistory(IMessage message)
    {
        AddToHistory(message, runIdOverride: null);
    }

    /// <summary>
    /// Adds a message to the conversation history, persisting it under an explicit run id when the
    /// current run id is unavailable (e.g. an out-of-band notification folded into history while the
    /// conversation is parked on an unresolved deferral, between runs). Falls back to
    /// <c>_currentRunId</c> when <paramref name="runIdOverride"/> is null.
    /// </summary>
    protected void AddToHistory(IMessage message, string? runIdOverride) =>
        AddToHistory(message, runIdOverride, retryFailedSave: false);

    /// <summary>
    /// <see cref="AddToHistory(IMessage, string?)"/>, and with <paramref name="retryFailedSave"/> the row's save
    /// gets a second attempt if its first fails (see <see cref="PersistRetryingOnceAsync"/>). For a Stop's rows:
    /// they were written with a retry before the Stop put them in the row chain (#1038).
    /// </summary>
    private protected void AddToHistory(IMessage message, string? runIdOverride, bool retryFailedSave)
    {
        message = BoundToolResult(message);

        lock (_historyLock)
        {
            message = NormalizeCanonicalOrder(message);
            ConversationHistory.Add(message);
            PublishJoinedHistory(message);
        }

        // Capture the primary loop's own usage into the conversation-wide ledger (#196). Descendant
        // usage is folded in separately via the SubAgentManager relay into the same ledger instance.
        if (UsageLedger != null && message is UsageMessage usageMessage)
        {
            CaptureAndPersistUsage(usageMessage);
        }

        // Fire-and-forget persistence
        if (Store != null)
        {
            var runId = runIdOverride;
            if (runId == null)
            {
                lock (_stateLock)
                {
                    runId = _currentRunId;
                }
            }

            if (runId != null)
            {
                TrackIssuedSave(
                    retryFailedSave
                        ? PersistRetryingOnceAsync(message, runId)
                        : PersistMessageAsync(message, runId, CancellationToken.None)
                );
            }
        }
    }

    private void TrackIssuedSave(Task save)
    {
        if (save.IsCompleted)
        {
            return;
        }

        lock (_issuedSaves)
        {
            _ = _issuedSaves.Add(save);
            _issuedSaveCount++;
        }

        IssuedSaveTrackedForTest?.Invoke();

        // Registered after the add, so a save that finished in between is still removed.
        _ = save.ContinueWith(
            static (done, state) => ((MultiTurnAgentBase)state!).ForgetIssuedSave(done),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private void ForgetIssuedSave(Task save)
    {
        bool caughtUp;
        bool settled;
        lock (_issuedSaves)
        {
            _ = _issuedSaves.Remove(save);
            caughtUp = _storeBacklogged && _issuedSaves.Count == 0;
            if (caughtUp)
            {
                _storeBacklogged = false;
            }

            settled = _settledNoticeOwed && _issuedSaves.Count == 0;
            if (settled)
            {
                _settledNoticeOwed = false;
            }
        }

        if (caughtUp)
        {
            Logger.LogInformation(
                "Thread {ThreadId} accepts input again: every transcript row waiting to be saved is saved",
                ThreadId
            );
        }

        if (settled)
        {
            // Off this thread, for the reason AnnounceWhenSettled gives.
            _ = ThreadPool.QueueUserWorkItem(
                static agent => agent.PublishTranscriptSettled(),
                this,
                preferLocal: false
            );
        }
    }

    /// <summary>
    /// Whether rows this agent issued are still waiting to be saved. Until the store takes them they exist only in
    /// this process: an owner that frees the agent meanwhile leaves them to disposal's last few attempts, and loses
    /// them if the store is still down then.
    /// </summary>
    private protected bool HasUnsavedRows
    {
        get
        {
            lock (_issuedSaves)
            {
                return _issuedSaves.Count > 0;
            }
        }
    }

    /// <summary>
    /// Asks for the rows still waiting to be saved, for an owner that keeps the agent loaded because of them. A row
    /// the store refused is tried again only when something asks (see <c>OrderedRowSaver</c>), and an idle agent has
    /// nothing else that will, so without this it would stay loaded long after the store recovered. The asks share
    /// the one join over issued saves, so a store that stays stuck holds one of them at most (#1039).
    /// </summary>
    private protected void AskForUnsavedRows() => _ = JoinIssuedSaves();

    /// <summary>Test seam: how many issued row saves have not finished.</summary>
    internal int UnsavedRowsForTest
    {
        get
        {
            lock (_issuedSaves)
            {
                return _issuedSaves.Count;
            }
        }
    }

    /// <summary>Test seam, null outside tests: runs once a row save has been counted as unsaved.</summary>
    internal Action? IssuedSaveTrackedForTest { get; set; }

    /// <summary>The default for <see cref="MaxUnsavedRows"/>.</summary>
    public const int DefaultMaxUnsavedRows = 200;

    /// <summary>
    /// How many transcript rows may be waiting to be saved before this agent refuses new input with a
    /// <see cref="TranscriptStoreUnresponsiveException"/> (#1038). Defaults to <see cref="DefaultMaxUnsavedRows"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rows are saved one at a time, in order, and none is ever dropped, so a store that stops answering keeps
    /// every later row queued in memory. Refusing new input is what bounds that queue: the run in progress
    /// finishes, its rows stay queued in order, and once the store has saved all of them the agent accepts
    /// input again by itself. Once refusing, it keeps refusing until every waiting row is saved, not just until
    /// the count dips below the limit, and meanwhile it asks for those rows every few seconds, so rows a store
    /// refused, rather than held, are tried again once it recovers.
    /// </para>
    /// <para>
    /// A healthy store keeps this count near zero: a row waits only for the rows ahead of it. A run issues its
    /// input, its answer, its usage and two rows per tool call, so a run of twenty tool calls issues about 45.
    /// The default lets a store that is briefly slow fall several such runs behind without refusing anyone,
    /// and still stops taking input within a few turns of a store that has stopped answering. The run in
    /// progress is not cut short, so one long run can take the queue past the limit; what the limit stops is
    /// every later input adding more.
    /// </para>
    /// <para>
    /// Only <c>SendAsync</c> and <c>TrySendAsync</c> are refused, before anything about the input is recorded
    /// or announced. The loop's own resumes of work it already accepted are not: refusing them would strand
    /// that work, not shorten the queue. For the same reason neither send refuses a report on work this agent
    /// already took on: a sub-agent it started finishing or asking a question, a workflow or a background task
    /// it started finishing. Refused, that result would be lost for good.
    /// </para>
    /// <para>
    /// A sub-agent takes its parent's value when it is built, spawned or rebuilt, so setting it on a root covers the
    /// tree. A deferred tool placeholder counts while it waits to be written, like any other row.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxUnsavedRows
    {
        get => Volatile.Read(ref _maxUnsavedRows);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            Volatile.Write(ref _maxUnsavedRows, value);
        }
    }

    /// <summary>
    /// Throws the <see cref="TranscriptStoreUnresponsiveException"/> a send of <paramref name="message"/> would
    /// throw now, for a caller that must be refused before it takes anything down to make that send: a sub-agent
    /// restart, whose failure cleanup disposes the loop and with it every row still waiting to be saved. A
    /// disposed agent refuses nothing here; it takes no input at all, and its owner rebuilds it.
    /// </summary>
    internal void ThrowIfRefusingNewInput(IMessage message)
    {
        if (!_isDisposed)
        {
            ThrowIfStoreBackloggedForNewInput(new UserInput([message]));
        }
    }

    /// <summary>
    /// <see cref="ThrowIfStoreBacklogged"/> for a sent input, unless all it carries is a report on work this agent
    /// already took on (see <see cref="ReportsOnAcceptedWork"/>).
    /// </summary>
    private void ThrowIfStoreBackloggedForNewInput(UserInput input)
    {
        if (!ReportsOnAcceptedWork(input))
        {
            ThrowIfStoreBacklogged();
        }
    }

    /// <summary>
    /// Whether every message in <paramref name="input"/> reports on work this agent already took on: a sub-agent
    /// it started finishing or asking a question, or a workflow or background task it started finishing. These
    /// arrive through the same send as new input, from the sub-agent manager, the workflow notifier and the
    /// sandbox's task notifier, and are told apart by kind. None can come from a client: the chat socket and the
    /// REST send build a text message from what the user typed. A peer agent's message, a to-do nudge or anything
    /// else is new input and is refused like a user's.
    /// </summary>
    private static bool ReportsOnAcceptedWork(UserInput input) =>
        input.Messages.Count > 0
        && input.Messages.TrueForAll(static message =>
            message
                is NotifyMessage
                {
                    NotifyKind: NotifyKinds.SubAgentCompletion
                        or NotifyKinds.DescendantQuestion
                        or NotifyKinds.WorkflowCompletion
                        or NotifyKinds.BackgroundTask
                }
        );

    /// <summary>
    /// Refuses new input while the store is behind by <see cref="MaxUnsavedRows"/> rows, from then until it has
    /// saved every waiting row (#1038). Called by both send paths before anything about the input is recorded.
    /// </summary>
    private void ThrowIfStoreBacklogged()
    {
        var limit = MaxUnsavedRows;
        int unsaved;
        var episode = 0L;
        lock (_issuedSaves)
        {
            unsaved = _issuedSaves.Count;
            if (!_storeBacklogged && unsaved < limit)
            {
                return;
            }

            if (!_storeBacklogged)
            {
                _storeBacklogged = true;
                episode = ++_backlogEpisode;
            }
        }

        if (episode != 0)
        {
            Logger.LogError(
                "Thread {ThreadId} refuses new input: {UnsavedRows} transcript rows are waiting to be saved (limit {Limit}) and the conversation store is not saving them",
                ThreadId,
                unsaved,
                limit
            );
            _ = RetryUnsavedRowsAsync(() => _storeBacklogged && _backlogEpisode == episode);
        }

        throw new TranscriptStoreUnresponsiveException(ThreadId, unsaved, limit);
    }

    /// <summary>
    /// How often the agent asks again for rows still waiting to be saved while it refuses input or owes readers a
    /// <see cref="TranscriptSettledMessage"/>, measured on <see cref="SaveWaitClock"/>.
    /// </summary>
    internal TimeSpan BacklogRetryInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Asks for the waiting rows every <see cref="BacklogRetryInterval"/> for as long as <paramref name="needed"/>,
    /// read under the issued-saves lock, holds. A store that answers late needs none of this, but a row a store
    /// refused is tried again only when something asks for the rows (see <c>OrderedRowSaver</c>), and once input
    /// is refused, or a run has completed and gone idle, nothing else will: without this, a store that had
    /// recovered would still be refused input, or its readers never told, for good. The asks share the one join
    /// over issued saves, so a store that stays stuck holds one of them at most (#1039).
    /// </summary>
    private async Task RetryUnsavedRowsAsync(Func<bool> needed)
    {
        try
        {
            while (true)
            {
                await Task.Delay(BacklogRetryInterval, SaveWaitClock, LifetimeToken).ConfigureAwait(false);
                lock (_issuedSaves)
                {
                    if (!needed())
                    {
                        return;
                    }
                }

                try
                {
                    await JoinIssuedSaves().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(
                        ex,
                        "Asking again for the unsaved transcript rows of thread {ThreadId} failed",
                        ThreadId
                    );
                }
            }
        }
        catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested)
        {
            // Disposed: the rows get their last chance from the disposal flush.
        }
    }

    /// <summary>
    /// How long run completion, or a compaction reading the store, waits for issued row saves before it goes
    /// ahead without them. A store that never answers would otherwise hold the run's terminal state and its
    /// completion for good.
    /// </summary>
    internal TimeSpan IssuedSavesWaitBudget { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The clock <see cref="IssuedSavesWaitBudget"/> is measured on. Tests replace it.</summary>
    internal TimeProvider SaveWaitClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Test seam, null outside tests: runs when run completion starts waiting for issued row saves, before
    /// anything about the run's end is visible.
    /// </summary>
    internal Action? WaitingForIssuedSavesForTest { get; set; }

    /// <summary>
    /// Test seam, null outside tests: runs when the wait for issued row saves has just run out of budget,
    /// before anything acts on that.
    /// </summary>
    internal Action? SaveWaitExpiredForTest { get; set; }

    /// <summary>
    /// Test seam, null outside tests: awaited with the completion message just before it is published,
    /// after the run's terminal ledger and lifecycle writes.
    /// </summary>
    internal Func<RunCompletedMessage, Task>? PublishingRunCompletionForTest { get; set; }

    /// <summary>
    /// Test seam: the last wait for issued row saves that ran out of budget, or a completed task if none did.
    /// Its rows can be visible in the store a moment before it completes, and until then completions skip waiting.
    /// </summary>
    internal Task ExpiredSaveWaitForTest => Volatile.Read(ref _expiredSaveWait) ?? Task.CompletedTask;

    /// <summary>
    /// Test seam: how many rounds the shared join over issued row saves has started, each one a call to
    /// <see cref="WaitForIssuedSavesAsync"/>. While a save is held this stays put however many waits come and go.
    /// </summary>
    internal int IssuedJoinRoundsForTest => Volatile.Read(ref _issuedJoinRounds);

    /// <summary>
    /// Waits for the row saves issued so far, for at most <see cref="IssuedSavesWaitBudget"/>, and reports
    /// whether they all finished. Past the budget the saves carry on in the background. While a wait that
    /// ran out is still unfinished this does not wait again: every row issued since is saved behind it.
    /// Cancellation, including one that lands as the budget runs out, is thrown. Every wait shares one join
    /// over the saves, so a wait that ends early leaves nothing of its own behind. When a wait runs out, or
    /// ends with a row the store refused still queued, a <see cref="TranscriptSettledMessage"/> follows once
    /// those saves finish and no row is left waiting to be saved (#1033).
    /// </summary>
    internal async Task<bool> WaitForIssuedSavesWithinBudgetAsync(string? runId, CancellationToken ct)
    {
        if (Volatile.Read(ref _expiredSaveWait) is { IsCompleted: false })
        {
            // Not waiting must not let a stop through either: nothing may report a stopped run completed.
            ct.ThrowIfCancellationRequested();
            Logger.LogWarning(
                "Run {RunId} on thread {ThreadId} goes ahead without waiting: message saves are still unfinished from a wait that ran out after {Budget}",
                runId,
                ThreadId,
                IssuedSavesWaitBudget
            );
            return false;
        }

        Task[] covered;
        lock (_issuedSaves)
        {
            covered = [.. _issuedSaves];
        }

        var issued = JoinIssuedSaves();
        try
        {
            await issued.WaitAsync(IssuedSavesWaitBudget, SaveWaitClock, ct).ConfigureAwait(false);
            if (Array.TrueForAll(covered, static save => save.IsCompleted))
            {
                return true;
            }

            // A compaction saver's drain returns once the store refuses a row again, and keeps that row queued, so
            // the join can finish within the budget while a row issued before this wait is still waiting. The run
            // goes ahead without that row, as after a wait that ran out, so readers are owed the same notice once
            // it is saved (#1033).
            Logger.LogWarning(
                "Run {RunId} on thread {ThreadId} goes ahead with a message save the store refused still queued",
                runId,
                ThreadId
            );
            AnnounceIfSettled();
            return false;
        }
        catch (TimeoutException)
        {
            SaveWaitExpiredForTest?.Invoke();
            // Recorded before a stop is honoured: the saves are as unfinished whatever ends this wait, and a run
            // restarted after the stop must skip its wait, not run out a second budget behind them (#1039).
            // The wait that records a join also announces when it finishes, so two waits that run out on the
            // same join send readers one notice, not two (#1033).
            if (!ReferenceEquals(Interlocked.Exchange(ref _expiredSaveWait, issued), issued))
            {
                AnnounceWhenSettled(issued);
            }
            // A stop that lands as the budget runs out still stops the run: nothing may report it completed.
            ct.ThrowIfCancellationRequested();
            Logger.LogWarning(
                "Run {RunId} on thread {ThreadId} goes ahead with message saves still unfinished after {Budget}",
                runId,
                ThreadId,
                IssuedSavesWaitBudget
            );
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Waiting for issued message saves failed for thread {ThreadId}", ThreadId);
            return false;
        }
    }

    // #1033: a completion that went ahead of its saves left readers that loaded the transcript on it without
    // those rows, and a store append publishes nothing, so the end of the join is announced. Off the thread
    // that finishes the join: that is whoever completed the last save, and publishing takes locks of its own.
    private void AnnounceWhenSettled(Task expired) =>
        _ = expired.ContinueWith(
            static (_, state) => ((MultiTurnAgentBase)state!).AnnounceIfSettled(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default
        );

    // A join can finish with rows still waiting: a compaction saver's drain returns once a row is refused again,
    // and keeps that row queued. Announced then, the notice reached readers before the row did, and nothing
    // announced it once it landed. So the notice waits for the last waiting row instead (ForgetIssuedSave).
    // That refused row is tried again only when something asks for it, and below MaxUnsavedRows no input is
    // refused, so no backlog retry asks: the rows are asked for on a schedule until the notice is paid.
    private void AnnounceIfSettled()
    {
        int waiting;
        var episode = 0L;
        lock (_issuedSaves)
        {
            waiting = _issuedSaves.Count;
            if (waiting > 0 && !_settledNoticeOwed)
            {
                _settledNoticeOwed = true;
                episode = ++_settlementEpisode;
            }
        }

        if (waiting == 0)
        {
            PublishTranscriptSettled();
        }
        else
        {
            Logger.LogDebug(
                "Thread {ThreadId}: {WaitingRows} transcript rows a run completed without are still waiting to be saved; readers are told once they are",
                ThreadId,
                waiting
            );

            // An owed notice already has its retry running.
            if (episode != 0)
            {
                _ = RetryUnsavedRowsAsync(() => _settledNoticeOwed && _settlementEpisode == episode);
            }
        }

        SettlementDecidedForTest?.Invoke(waiting);
    }

    /// <summary>
    /// Test seam, null outside tests: runs once a wait that ran out has finished its join and the agent has acted on
    /// it, with how many rows were still waiting to be saved: none means the notice has just been published, more
    /// means it is owed until they are saved.
    /// </summary>
    internal Action<int>? SettlementDecidedForTest { get; set; }

    /// <summary>Test seam, null outside tests: runs as each transcript-settled notice is about to be published.</summary>
    internal Action? PublishingTranscriptSettledForTest { get; set; }

    private void PublishTranscriptSettled()
    {
        try
        {
            PublishingTranscriptSettledForTest?.Invoke();
            Logger.LogInformation(
                "Thread {ThreadId}: the message saves a run completed without have finished; telling readers",
                ThreadId
            );
            _ = PublishToAllAsync(new TranscriptSettledMessage(ThreadId), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Best effort, like every other live notice: a reader that misses it still has the stored rows.
            Logger.LogDebug(ex, "Failed to publish the transcript-settled notice for thread {ThreadId}", ThreadId);
        }
    }

    /// <summary>
    /// The join every wait for issued saves shares: the one still running, or a new one once the last has
    /// finished. It completes once every save issued before its final round has finished, so sharing an
    /// older join still covers the rows issued after it began.
    /// </summary>
    private Task JoinIssuedSaves()
    {
        TaskCompletionSource joined;
        lock (_issuedSaves)
        {
            if (_issuedJoin is { } running)
            {
                return running;
            }

            joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _issuedJoin = joined.Task;
        }

        // Started outside the lock: WaitForIssuedSavesAsync is virtual and may take locks of its own.
        _ = RunIssuedJoinAsync(joined);
        return joined.Task;
    }

    private async Task RunIssuedJoinAsync(TaskCompletionSource joined)
    {
        try
        {
            while (true)
            {
                long covered;
                lock (_issuedSaves)
                {
                    covered = _issuedSaveCount;
                }

                _ = Interlocked.Increment(ref _issuedJoinRounds);
                await WaitForIssuedSavesAsync().ConfigureAwait(false);

                // Ended in the same lock that counts issued saves and hands this join out, so no wait can
                // take it after a save it does not cover was issued.
                lock (_issuedSaves)
                {
                    if (_issuedSaveCount == covered)
                    {
                        _issuedJoin = null;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (_issuedSaves)
            {
                _issuedJoin = null;
            }

            _ = joined.TrySetException(ex);
            // Observed here so a fault no wait is left to see is not re-raised by the finaliser; a wait that
            // awaits the join still gets it.
            _ = joined.Task.Exception;
            return;
        }

        _ = joined.TrySetResult();
    }

    /// <summary>
    /// Completes once every row save issued so far has finished. Must not wait indefinitely on a store
    /// that refuses writes, and should not fault; a failed save is reported where it happens. Callers bound
    /// the wait by <see cref="IssuedSavesWaitBudget"/> in case a store never answers.
    /// </summary>
    protected virtual Task WaitForIssuedSavesAsync()
    {
        Task[] issued;
        lock (_issuedSaves)
        {
            issued = [.. _issuedSaves];
        }

        return issued.Length == 0 ? Task.CompletedTask : Task.WhenAll(issued);
    }

    /// <summary>
    /// The single seam every tool result crosses on its way into history. Producers bound their
    /// own output too (the executor, the deferred path), so for those this is a no-op; the paths
    /// that have no producer-side bound — a provider reporting a server-side tool it executed
    /// itself, or host code injecting a result — are caught here, so the stored and replayed copy
    /// is always within <see cref="ToolResultLimits"/>. Returns <paramref name="message"/> itself
    /// when nothing had to be cut.
    /// </summary>
    private IMessage BoundToolResult(IMessage message)
    {
        switch (message)
        {
            case ToolCallResultMessage single:
                if (!ToolResultLimits.TryApply(single.ToToolCallResult(), out var boundedSingle))
                {
                    return message;
                }

                LogToolResultTruncated(single.ToolCallId, single.ToolName, single.Result);
                return single with
                {
                    Result = boundedSingle.Result,
                    ContentBlocks = boundedSingle.ContentBlocks,
                    IsTruncated = true,
                    OriginalBytes = boundedSingle.OriginalBytes,
                };

            case ToolsCallResultMessage plural:
                ImmutableList<ToolCallResult>.Builder? builder = null;
                for (var i = 0; i < plural.ToolCallResults.Count; i++)
                {
                    var original = plural.ToolCallResults[i];
                    if (!ToolResultLimits.TryApply(original, out var bounded))
                    {
                        continue;
                    }

                    LogToolResultTruncated(original.ToolCallId, original.ToolName, original.Result);
                    builder ??= plural.ToolCallResults.ToBuilder();
                    builder[i] = bounded;
                }

                return builder == null ? message : plural with { ToolCallResults = builder.ToImmutable() };

            default:
                return message;
        }
    }

    private void LogToolResultTruncated(string? toolCallId, string? toolName, string? original)
    {
        Logger.LogWarning(
            "Tool result truncated before entering history: ToolCallId={ToolCallId}, FunctionName={FunctionName}, OriginalBytes={OriginalBytes}, MaxResultBytes={MaxResultBytes}",
            toolCallId,
            toolName,
            Encoding.UTF8.GetByteCount(original ?? string.Empty),
            ToolResultLimits.MaxResultBytes
        );
    }

    /// <summary>
    /// Records the primary loop's usage into the conversation-wide ledger and, when a store is configured,
    /// persists the updated aggregate snapshot (fire-and-forget). The snapshot reflects both this primary
    /// usage and any descendant usage already folded in via the SubAgentManager relay (#196).
    /// </summary>
    private void CaptureAndPersistUsage(UsageMessage usageMessage)
    {
        var ledger = UsageLedger;
        if (ledger is null)
        {
            return;
        }

        var record = UsageRecordMapper.FromUsageMessage(
            usageMessage,
            ThreadId,
            UsageExecutionKind.Primary,
            DefaultOptions.ModelId
        );
        ledger.RecordUsage(record);

        EnsureUsageWriter()?.Schedule();
    }

    /// <summary>
    /// Schedules a durable write of the current usage ledger snapshot + records for the root conversation
    /// through the serialized writer. Handed to the SubAgentManager so a descendant's usage is made durable
    /// when it is observed — including a late/background descendant that finishes after the root's last
    /// provider call — rather than waiting for a future primary usage event to flush it. Coalesced with the
    /// primary loop's own writes so the two paths cannot interleave or race an older snapshot (#196).
    /// </summary>
    protected Task PersistCurrentUsageAsync()
    {
        EnsureUsageWriter()?.Schedule();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Lazily creates the per-conversation serialized usage writer once both a ledger and store exist. The
    /// persist delegate reads the ledger's latest snapshot at write time, so coalesced writes always persist
    /// the newest state. Returns null when usage accounting is not configured for this agent.
    /// </summary>
    private UsagePersistenceWriter? EnsureUsageWriter()
    {
        var existing = _usageWriter;
        if (existing != null)
        {
            return existing;
        }

        var ledger = UsageLedger;
        var store = Store;
        if (ledger is null || store is null)
        {
            return null;
        }

        lock (_usageWriterLock)
        {
            return _usageWriter ??= new UsagePersistenceWriter(
                ct => PersistUsageSnapshotAsync(store, ledger, ct),
                onError: ex => Logger.LogWarning(ex, "Failed to persist usage snapshot for thread {ThreadId}", ThreadId)
            );
        }
    }

    private async Task PersistUsageSnapshotAsync(IConversationStore store, UsageLedger ledger, CancellationToken ct)
    {
        // One capture: the durable watermark below advances to the aggregate's revision, which is only safe
        // when the records appended with it cover that revision.
        var (aggregate, records) = ledger.SnapshotWithRecords(CurrentUsageCompleteness);
        lock (_usageWriterLock)
        {
            if (records.Count == 0 && _aggregateOnlyUsage is { } persisted)
            {
                aggregate = persisted with
                {
                    FoldedRevision = Math.Max(persisted.FoldedRevision, aggregate.FoldedRevision),
                    Completeness = (UsageCompleteness)
                        Math.Max((int)persisted.Completeness, (int)aggregate.Completeness),
                };
            }
        }

        if (store is not IConversationUsageStore)
        {
            await ConversationUsageProjection.SaveAsync(store, aggregate, records, ct).ConfigureAwait(false);
            return;
        }

        long lastDurableRevision;
        lock (_usageWriterLock)
        {
            lastDurableRevision = _lastDurableUsageRevision;
        }

        var changedRecords = records.Where(record => record.Revision > lastDurableRevision).ToArray();
        await ConversationUsageProjection.SaveAsync(store, aggregate, changedRecords, ct).ConfigureAwait(false);

        lock (_usageWriterLock)
        {
            _lastDurableUsageRevision = Math.Max(_lastDurableUsageRevision, aggregate.FoldedRevision);
            if (changedRecords.Length > 0)
            {
                _aggregateOnlyUsage = null;
            }
        }
    }

    /// <summary>Current terminal-completeness state to stamp on the persisted aggregate (thread-safe read).</summary>
    private UsageCompleteness CurrentUsageCompleteness
    {
        get
        {
            lock (_usageWriterLock)
            {
                return _usageCompleteness;
            }
        }
    }

    /// <summary>
    /// Advances the persisted usage completeness. A terminal run outcome (<paramref name="force"/> = true)
    /// sets it authoritatively — including a fault's Partial, which a later disposal flush must not upgrade.
    /// A best-effort caller (disposal, <paramref name="force"/> = false) only advances it from the live
    /// InProgress default, so it can stamp Complete when no run-level outcome was recorded without clobbering
    /// a run's Partial (#196).
    /// </summary>
    private void SetUsageCompleteness(UsageCompleteness completeness, bool force)
    {
        lock (_usageWriterLock)
        {
            if (force || _usageCompleteness == UsageCompleteness.InProgress)
            {
                _usageCompleteness = completeness;
            }
        }
    }

    /// <summary>
    /// Broadcasts a live conversation-usage frame to the current run's subscribers whenever the folded
    /// aggregate changes, so the client usage banner reflects sub-agent / workflow descendant spend live
    /// rather than only after a reload of the persisted aggregate (#196, BUG 1). Wired as the usage ledger's
    /// aggregate-changed callback. The frame is transient (<see cref="ITransientMessage"/>): never buffered,
    /// added to history, or persisted — a reconnecting client restores the authoritative figure from the
    /// persisted aggregate. Best-effort and non-blocking; a publish fault must never fault the usage path.
    /// </summary>
    protected void PublishUsageAggregateFrame(ConversationUsageAggregate aggregate)
    {
        if (aggregate is null)
        {
            return;
        }

        try
        {
            var frame = ConversationUsageMessage.FromAggregate(aggregate, ThreadId);
            _ = PublishToAllAsync(frame, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to publish live usage frame for thread {ThreadId}", ThreadId);
        }
    }

    /// <summary>
    /// Broadcasts a live <c>conversation_todo</c> frame to the current subscribers whenever the
    /// conversation's task tool reports a board change (#583, PR 2), so the client panel updates mid-run
    /// instead of only on reload. The frame is transient (<see cref="ITransientMessage"/>): never
    /// buffered, added to history, or persisted — a reconnecting client restores the authoritative board
    /// from <c>GET /conversations/{id}/todos</c>. Best-effort and non-blocking; a publish fault must
    /// never fault the tool call that mutated the board. Mirrors
    /// <see cref="PublishUsageAggregateFrame"/> in every one of those choices.
    /// </summary>
    /// <remarks>
    /// PUBLIC where its usage sibling is protected, because the wiring direction differs: the usage
    /// ledger is constructed BY the loop, so the loop hands the callback inward, while the task tool is
    /// constructed by the HOST (it lives in a leaf assembly this one cannot reference) and registered on
    /// the conversation's function registry before the loop exists. The host therefore wires the tool's
    /// change hook to this method from outside, after construction. The thread id on the frame is THIS
    /// loop's <see cref="MultiTurnAgentBase.ThreadId"/>, never the snapshot's own stamp: sub-agents share
    /// the parent conversation's board (their registries close over the parent's tool instance), and a
    /// frame stamped with an acting sub-agent's thread would be silently dropped by the client, which
    /// only accepts frames for the open conversation.
    /// </remarks>
    /// <param name="capture">
    ///     Produces the board to publish; a null result is ignored. Taken as a delegate — not a
    ///     ready-made snapshot — so the CAPTURE runs inside this method's guard: #587 made
    ///     <c>GetTodoBoardSnapshot</c> deliberately partial (an unmapped status member throws), and a
    ///     capture evaluated at the call site would throw before ever reaching this try, landing in the
    ///     task tool's last-resort catch and silently taking the durable save's <c>Schedule()</c> down
    ///     with it.
    /// </param>
    public void PublishTodoBoardFrame(Func<TodoBoardSnapshot?> capture)
    {
        ArgumentNullException.ThrowIfNull(capture);

        try
        {
            var snapshot = capture();
            if (snapshot is null)
            {
                return;
            }

            var frame = ConversationTodoMessage.FromSnapshot(snapshot, ThreadId);
            _ = PublishToAllAsync(frame, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Warning, not Debug: a capture fault here is the loud runtime failure #587 bought on
            // purpose (an unmapped status member), not best-effort publish noise.
            Logger.LogWarning(ex, "Failed to capture or publish live todo-board frame for thread {ThreadId}", ThreadId);
        }
    }

    /// <summary>
    /// Awaits any pending/in-flight usage write so the latest snapshot is durable before run completion or
    /// disposal proceeds. Best-effort: a persistence fault must not fault the caller's lifecycle (#196).
    /// <paramref name="forceWrite"/> = true (shutdown) writes a fresh snapshot and drains everything, including
    /// observations scheduled meanwhile; false (run completion) waits only for what was already scheduled
    /// (#855). Only cancellation of <paramref name="ct"/> propagates.
    /// </summary>
    private async Task FlushUsageAsync(bool forceWrite = true, CancellationToken ct = default)
    {
        var writer = _usageWriter;
        if (writer is null)
        {
            return;
        }

        try
        {
            // Force a fresh write of the latest snapshot — including the terminal completeness just set —
            // rather than only draining an already-pending observation. A terminal flush with nothing
            // pending would otherwise never persist the Complete/Partial state (#196, BUG 2).
            if (forceWrite)
            {
                writer.Schedule();
            }
            var durable = await (forceWrite ? writer.FlushAsync() : writer.WaitForScheduledAsync()).WaitAsync(ct);
            if (!durable)
            {
                Logger.LogError(
                    "Usage flush did not achieve durability for thread {ThreadId}; final usage may remain only in memory",
                    ThreadId
                );
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Usage flush failed for thread {ThreadId}", ThreadId);
        }
    }

    /// <summary>
    /// Gets a thread-safe point-in-time copy of canonical history, including compaction checkpoints.
    /// Canonical messages are appended before a subscriber can observe run completion.
    /// </summary>
    /// <returns>A read-only list containing the current conversation history</returns>
    public IReadOnlyList<IMessage> GetHistorySnapshot()
    {
        lock (_historyLock)
        {
            return [.. ConversationHistory.Where(ReplayMessagePolicy.IsCanonicalOrControl)];
        }
    }

    /// <summary>
    /// Gets messages with the system prompt prepended if configured.
    /// This is a helper to avoid code duplication across implementations.
    /// </summary>
    /// <returns>Messages ready to send to the LLM</returns>
    protected IEnumerable<IMessage> GetMessagesWithSystemPrompt()
    {
        // A compaction checkpoint row is a durable audit row, never a provider message: with compaction
        // off (rolled back, killed, or never configured) the raw history goes out without it. The OpenAI
        // converter rejects unknown message types outright, so leaving the row in would turn a rollback
        // into a failed request on every thread that ever compacted (#686 AC 8).
        IReadOnlyList<IMessage> history;
        lock (_historyLock)
        {
            // Preserve SDK prompt construction: the public snapshot alone filters SDK fragments.
            history = [.. ConversationHistory.Where(m => m is not CompactionCheckpointMessage)];
        }

        if (!string.IsNullOrEmpty(SystemPrompt))
        {
            var systemMessage = new TextMessage { Text = SystemPrompt, Role = Role.System };
            return new IMessage[] { systemMessage }.Concat(history);
        }

        return history;
    }

    /// <summary>
    /// Restores conversation history from the store by appending loaded messages.
    /// </summary>
    protected void RestoreHistory(IReadOnlyList<IMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        lock (_historyLock)
        {
            // Seed once, then carry each generation's last stored order through the batch.
            // Repeated backward searches turn distinct-generation restores into quadratic work.
            var lastOrders = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var existing in ConversationHistory)
            {
                if (
                    TakesPartInOrderFixUp(existing)
                    && existing.GenerationId is { } generation
                    && existing.MessageOrderIdx is { } index
                )
                {
                    lastOrders[generation] = index;
                }
            }

            // The orders taken so far by each generation this batch starts.
            var taken = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
            foreach (var message in messages)
            {
                var normalized = message;
                if (
                    TakesPartInOrderFixUp(message)
                    && message.GenerationId is { } generation
                    && message.MessageOrderIdx is { } index
                )
                {
                    int? last = lastOrders.TryGetValue(generation, out var stored) ? stored : null;
                    // Rows persist fire-and-forget, so the store can commit a row after a later row of its own
                    // generation: a tool call can land after its own result. Such a row keeps its stored order,
                    // which is where it was appended. Renumbering it behind the result put the result first, and
                    // the provider rejected the recovered history on every turn. A tie is still renumbered, and
                    // so is every row of a generation that was already in history before this batch.
                    var orders = taken.GetValueOrDefault(generation);
                    if (orders is null || index >= orders.Max || index == last || !orders.Add(index))
                    {
                        normalized = NormalizeCanonicalOrder(message, index, last);
                        if (orders is not null && !orders.Add(normalized.MessageOrderIdx!.Value))
                        {
                            // A kept row can leave the last order below one already taken.
                            normalized = NormalizeCanonicalOrder(message, index, orders.Max);
                            _ = orders.Add(normalized.MessageOrderIdx!.Value);
                        }
                        else if (orders is null && last is null)
                        {
                            taken[generation] = [normalized.MessageOrderIdx!.Value];
                        }
                    }

                    // Use the actual stored order: unrecognized canonical types are not cloned.
                    lastOrders[generation] = normalized.MessageOrderIdx!.Value;
                }
                ConversationHistory.Add(normalized);
            }
        }
    }

    /// <summary>
    /// Adds a message that represents a deferred tool-call placeholder, waiting on persistence
    /// to complete before returning. Used by <c>MultiTurnAgentLoop</c> when a tool handler
    /// returns <see cref="ToolHandlerResult.Deferred"/>: the placeholder must
    /// be durable in the store before any subscriber sees it, so a webhook-triggered
    /// <c>ResolveToolCallAsync</c> can safely call <see cref="IConversationStore.ReplaceMessageAsync"/>
    /// without racing the placeholder's persistence.
    /// </summary>
    /// <remarks>
    /// Persistence runs first; the in-memory append happens only after the store has accepted
    /// the message. If persistence fails, the exception propagates and no in-memory state is
    /// mutated — callers (e.g., <c>MultiTurnAgentLoop.ExecuteAndPublishToolCallAsync</c>) are
    /// responsible for unwinding any pre-registered deferred entries on failure. The
    /// non-deferred <see cref="AddToHistory(IMessage)"/> path remains fire-and-forget; synchronous
    /// persistence is only required where in-place replacement is on the table.
    /// </remarks>
    protected async Task AddDeferredToHistoryAsync(IMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (Store != null)
        {
            string? runId;
            lock (_stateLock)
            {
                runId = _currentRunId;
            }

            if (runId != null)
            {
                // Persist BEFORE the in-memory append so a failure leaves no orphaned entry
                // in ConversationHistory. Letting the exception propagate is intentional —
                // the deferred-tool guarantee is load-bearing for webhook resolution.
                var persisted = MessagePersistenceConverter.ToPersistedMessage(message, ThreadId, runId);
                var placing = AppendDeferredPlaceholderAsync(persisted, ct);
                // An unsaved row like any other until it is written, fails or is withdrawn: a placeholder held
                // behind a slow store counts toward MaxUnsavedRows (#1038). Tracked through a continuation that
                // never faults, because the join over issued saves must not.
                TrackIssuedSave(
                    placing.ContinueWith(
                        static _ => { },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    )
                );
                await placing;
            }
        }

        lock (_historyLock)
        {
            message = NormalizeCanonicalOrder(message);
            ConversationHistory.Add(message);
            PublishJoinedHistory(message);
        }
    }

    /// <summary>
    /// Writes a deferred placeholder once every row issued before it is saved, and waits for it. A failure must
    /// propagate. Override when the overriding type saves rows some other way, so the placeholder still cannot
    /// overtake its call.
    /// </summary>
    /// <remarks>
    /// The base takes its turn in the same chain as <see cref="PersistMessageAsync"/>: written directly, a
    /// placeholder reached the store ahead of a row still held there, and every row after it could follow
    /// (#1038). <paramref name="ct"/> withdraws it only while it waits its turn: nothing is written, and the
    /// rows issued after it wait for the ones before it instead, so the chain keeps its order and nothing of
    /// the placeholder is left behind. A write that has started is settled, and only disposal cuts it short,
    /// as a row the caller must then record rather than unwind.
    /// </remarks>
    protected virtual async Task AppendDeferredPlaceholderAsync(PersistedMessage persisted, CancellationToken ct)
    {
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_issuedSaves)
        {
            previous = _lastRowSave;
            _lastRowSave = saved.Task;
        }

        if (!previous.IsCompleted)
        {
            PlaceholderWaitingItsTurnForTest?.Invoke();
        }

        try
        {
            await previous.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = previous.ContinueWith(
                static (_, state) => ((TaskCompletionSource)state!).TrySetResult(),
                saved,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            throw;
        }

        try
        {
            await Store!.AppendMessagesAsync(ThreadId, [persisted], LifetimeToken).ConfigureAwait(false);
        }
        finally
        {
            // Failed or not, the append has returned, so the rows behind it may go.
            _ = saved.TrySetResult();
        }
    }

    /// <summary>Test seam, null outside tests: a deferred placeholder is about to wait for rows issued before it.</summary>
    internal Action? PlaceholderWaitingItsTurnForTest { get; set; }

    /// <summary>
    /// Last chance at disposal to write rows still waiting to be saved. Must not throw. Runs after every
    /// stream has ended, whatever else disposal did, because a faulted run is when those rows matter most.
    /// </summary>
    protected virtual Task FlushPendingSavesAsync() => Task.CompletedTask;

    /// <summary>
    /// Replaces the most recent <see cref="ToolCallResultMessage"/> in history that has the
    /// given <c>ToolCallId</c>, applying <paramref name="updater"/> to compute the new value.
    /// Returns the (old, new) pair so the caller can publish the updated message and persist
    /// the change via <see cref="ReplacePersistedAsync"/>.
    /// </summary>
    /// <remarks>
    /// Idempotency is the updater's responsibility — typically the updater short-circuits and
    /// returns <c>existing</c> unchanged when the resolution has already been applied with the
    /// same content. The base method only enforces "must exist".
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no <see cref="ToolCallResultMessage"/> with the given ToolCallId is in history.
    /// </exception>
    protected (ToolCallResultMessage Old, ToolCallResultMessage New) UpdateToolResultByCallId(
        string toolCallId,
        Func<ToolCallResultMessage, ToolCallResultMessage> updater
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(toolCallId);
        ArgumentNullException.ThrowIfNull(updater);

        lock (_historyLock)
        {
            var index = ConversationHistory.FindLastIndex(m =>
                m is ToolCallResultMessage tcr && tcr.ToolCallId == toolCallId
            );
            if (index < 0)
            {
                throw new InvalidOperationException(
                    $"No ToolCallResultMessage with ToolCallId '{toolCallId}' found in history."
                );
            }

            var old = (ToolCallResultMessage)ConversationHistory[index];
            var updated = updater(old);
            ConversationHistory[index] = updated;
            if (!ReferenceEquals(old, updated))
            {
                PublishJoinedHistory(updated);
            }
            return (old, updated);
        }
    }

    /// <summary>
    /// Persists the replacement of a previously-appended <see cref="ToolCallResultMessage"/>
    /// in the store, addressing it by its deterministic Id (<c>tcr:{threadId}:{toolCallId}</c>).
    /// Failures are logged and swallowed — in-memory mutation is the source of truth for the
    /// running loop; persistence becomes eventually consistent.
    /// </summary>
    protected async Task ReplacePersistedAsync(
        ToolCallResultMessage old,
        ToolCallResultMessage updated,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(updated);

        if (Store == null)
        {
            return;
        }

        if (string.IsNullOrEmpty(updated.ToolCallId))
        {
            // Without a ToolCallId we can't construct the deterministic Id. Should not happen
            // for valid tool-call results.
            Logger.LogWarning("Cannot persist replacement: ToolCallId is null/empty");
            return;
        }

        string? runId;
        lock (_stateLock)
        {
            runId = _currentRunId ?? _latestRunId;
        }

        runId ??= old.RunId ?? updated.RunId ?? string.Empty;

        try
        {
            var persisted = MessagePersistenceConverter.ToPersistedMessage(updated, ThreadId, runId);
            await Store.ReplaceMessageAsync(ThreadId, persisted, ct);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                ex,
                "Failed to persist deferred-tool resolution for ToolCallId={ToolCallId}",
                updated.ToolCallId
            );
        }
    }

    #endregion

    #region Persistence

    internal Task RecoverHistoryIfNeededAsync(CancellationToken ct = default) =>
        _historyRecovered ? Task.CompletedTask : RecoverAsync(ct);

    /// <summary>
    /// Persists a message to the store. Called by AddToHistory when a store is configured.
    /// Override to customize persistence behavior. The base saves one row at a time, in the order they were
    /// issued: run completion may stop waiting for a slow save, and a later row must not overtake it.
    /// </summary>
    /// <param name="message">The message to persist</param>
    /// <param name="runId">The current run ID</param>
    /// <param name="ct">Cancellation token</param>
    protected virtual Task PersistMessageAsync(IMessage message, string runId, CancellationToken ct) =>
        PersistInOrderAsync(message, runId, attempts: 1, ct);

    /// <summary>
    /// Persists a row as <see cref="PersistMessageAsync"/> does, but an append that fails is tried once more, in
    /// the row's turn, before the next row goes. Override where <see cref="PersistMessageAsync"/> is overridden
    /// to save rows some other way.
    /// </summary>
    private protected virtual Task PersistRetryingOnceAsync(IMessage message, string runId) =>
        PersistInOrderAsync(message, runId, attempts: 2, CancellationToken.None);

    private Task PersistInOrderAsync(IMessage message, string runId, int attempts, CancellationToken ct)
    {
        if (Store == null)
        {
            return Task.CompletedTask;
        }

        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_issuedSaves)
        {
            previous = _lastRowSave;
            _lastRowSave = saved.Task;
        }

        return SaveAfterAsync(previous, message, runId, saved, attempts, ct);
    }

    private async Task SaveAfterAsync(
        Task previous,
        IMessage message,
        string runId,
        TaskCompletionSource saved,
        int attempts,
        CancellationToken ct
    )
    {
        try
        {
            PersistedMessage persisted;
            try
            {
                // Converted before the first await, so the row is stamped when it is issued, not when the save
                // ahead of it finally lets it through.
                persisted = MessagePersistenceConverter.ToPersistedMessage(message, ThreadId, runId);
            }
            finally
            {
                // Waited for on every path, a row that cannot be converted included: this save finishing is what
                // lets the next row through, so it must not finish ahead of the row before it (#1038). Never
                // faults: every save completes its own source whatever happened to it.
                await previous.ConfigureAwait(false);
            }

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await Store!.AppendMessagesAsync(ThreadId, [persisted], ct).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (attempt < attempts && !ct.IsCancellationRequested)
                {
                    Logger.LogInformation(ex, "Saving row {RowId} failed; trying it once more", persisted.Id);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to persist message");
        }
        finally
        {
            _ = saved.TrySetResult();
        }
    }

    /// <summary>
    /// Updates thread metadata in the store. Called after each run completes.
    /// Override to include additional metadata (e.g., session mappings).
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    protected virtual async Task UpdateMetadataAsync(CancellationToken ct)
    {
        if (Store == null)
        {
            return;
        }

        try
        {
            string? latestRun;
            lock (_stateLock)
            {
                latestRun = _latestRunId;
            }

            // Atomic, so Properties, SessionMappings and ownership are carried from the row as it is
            // at write time. A separate load then save drops whatever another writer (usage, the
            // capability tier view, the todo board) set in between, and this runs after every run.
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await Store.UpdateMetadataAsync(
                ThreadId,
                existing => new ThreadMetadata
                {
                    ThreadId = ThreadId,
                    CurrentRunId = null, // Only save when run is complete
                    LatestRunId = latestRun,
                    LastUpdated = now,
                    Properties = existing?.Properties,
                    SessionMappings = existing?.SessionMappings,

                    // Ownership is CARRIED, never recomputed. This method rebuilds the record from
                    // scratch, and the store upserts all four owner columns unconditionally, so a
                    // field omitted here is a field written back as NULL. Because this runs after
                    // every completed run, omitting them un-stamped the conversation on its very
                    // first turn - and under Identity:Enforce a null tenant reads as "no such
                    // conversation", so the owner lost their own conversation the moment they used it.
                    //
                    // Recomputing is not an option at this layer even if it were desirable: an agent
                    // run is a background task that outlives the HTTP request, so there is no
                    // principal here to recompute from. Carrying what creation already established
                    // is the only correct behaviour.
                    TenantId = existing?.TenantId,
                    OwnerUserId = existing?.OwnerUserId,
                    OwnerAppId = existing?.OwnerAppId,
                    Visibility = existing?.Visibility,
                },
                ct
            );
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to update thread metadata");
        }
    }

    /// <summary>
    /// Recovers conversation state from the persistence store.
    /// Call this before starting the agent to restore previous conversation.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>
    /// True if conversation history was actually restored; false if nothing was — no stored state
    /// exists, the thread has zero message rows, or every stored row was unrestorable. All three are
    /// the same observable outcome (an empty history), so they answer the same way.
    /// </returns>
    public virtual async Task<bool> RecoverAsync(CancellationToken ct = default)
    {
        if (Store == null)
        {
            throw new InvalidOperationException("No persistence store configured");
        }

        // Load metadata first. We do NOT mark recovery complete until a load has finished
        // (or is definitively empty); marking it up front would poison _historyRecovered if a
        // transient store/IO/deserialization fault threw here, causing a later retry to skip
        // recovery and start with empty history.
        var metadata = await Store.LoadMetadataAsync(ThreadId, ct);
        if (metadata == null)
        {
            Logger.LogDebug("No stored metadata found for thread {ThreadId}", ThreadId);
            _historyRecovered = true;
            return false;
        }

        RecoveredMetadata = metadata;

        // Load messages
        var persistedMessages = await Store.LoadMessagesAsync(ThreadId, ct);
        if (persistedMessages.Count == 0)
        {
            Logger.LogDebug("No stored messages found for thread {ThreadId}", ThreadId);
            _historyRecovered = true;

            // Some recoverable state (e.g. notify_waits) is persisted separately from message
            // history and must be restored even when there are zero message rows for this thread.
            await OnThreadRecoveredAsync(ct);
            return false;
        }

        // Mark recovery complete before restoring so the guard prevents a second recover from
        // appending history twice (RestoreHistory appends). At this point the load has
        // succeeded, so the flag cannot be poisoned by a transient fault.
        _historyRecovered = true;

        // Convert persisted messages back to IMessages, degrading PER-RECORD (#489): one
        // undeserializable/corrupt row must not abort recovery of its healthy siblings. Converting the
        // whole batch in one shot (FromPersistedMessages) threw on the first bad row and lost every
        // record, and — because SubAgentManager.RestartRunAsync recovers through this same method with
        // no failure handling of its own (its enclosing catch is teardown-and-rethrow) — a single
        // corrupt record aborted the entire restart. The same call then drops any tool call/result the
        // skip (or a lost append) left without its partner (#495).
        //
        // Both halves live in MessagePersistenceConverter.FromPersistedMessagesResilient, which is also
        // what WorkflowControllerEndpoint.GetTranscriptAsync reads through (#498), so the restore sites
        // cannot drift apart. See that method's remarks for why the skip and the pairing sweep are one
        // operation and why the sweep runs unconditionally.
        //
        // The skip count is accumulated HERE rather than read back from the converter because it is one
        // term of the partition asserted below: the callback fires exactly once per row the converter
        // could not read, so unreadableCount is that count by construction.
        var unreadableCount = 0;
        var messages = MessagePersistenceConverter.FromPersistedMessagesResilient(
            persistedMessages,
            onSkipped: (persisted, ex) =>
            {
                unreadableCount++;
                LogSkippedRecord(persisted, ex);
            },
            cancellationToken: ct
        );

        // Restore history
        RestoreHistory(messages);

        // Restore state
        lock (_stateLock)
        {
            _latestRunId = metadata.LatestRunId;
        }

        // Give implementations a chance to seed in-memory state from the restored history
        // (e.g., MultiTurnAgentLoop rebuilds its deferred-tool registry here).
        await OnHistoryRestoredAsync(messages, ct);

        // Restore any other recoverable state that isn't derived from message history (e.g.
        // notify_waits, which are keyed by thread in a separate table). Called exactly once per
        // recovery — this is the non-empty-history counterpart to the call on the early-return
        // branch above.
        await OnThreadRecoveredAsync(ct);

        // Report what was ATTEMPTED and what was LOST, not just what survived: "Recovered 1 messages"
        // at Information is indistinguishable from a healthy single-message thread even when 10,000
        // rows were dropped, and correlating that by hand against 10,000 preceding warnings is not a
        // thing an operator does. The three counts partition the attempted total exactly
        // (restored + unreadable + unpaired == attempted), so no drop can hide between them, and the
        // line is raised to Warning whenever anything was dropped at all.
        var unpairedCount = persistedMessages.Count - unreadableCount - messages.Count;
        Logger.Log(
            unreadableCount + unpairedCount > 0 ? LogLevel.Warning : LogLevel.Information,
            "Recovered {MessageCount} of {AttemptedCount} persisted records for thread {ThreadId} "
                + "({UnreadableCount} unreadable, {UnpairedCount} unpaired tool messages dropped). "
                + "LatestRunId: {LatestRunId}",
            messages.Count,
            persistedMessages.Count,
            ThreadId,
            unreadableCount,
            unpairedCount,
            metadata.LatestRunId
        );

        // "Recovered" means messages were actually restored. The zero-row branch above already
        // returns false for that same observable outcome, so an all-corrupt load — which restores
        // nothing — must not answer true and contradict it (or the documented meaning above).
        return messages.Count > 0;
    }

    /// <summary>
    /// Reports one persisted row that could not be read back, on the line its category deserves.
    /// </summary>
    /// <remarks>
    /// The two categories get separate lines because they mean different things to an operator, even
    /// though the OUTCOME is deliberately identical (skip the row, keep the siblings): an
    /// <see cref="UnknownMessageTypeDiscriminatorException"/> is well-formed data carrying a $type this
    /// binary does not know — written by a NEWER binary — so during a rollback window it can drop a
    /// large slice of history for a reason that is not corruption at all, and an operator needs to be
    /// able to grep the two apart.
    /// </remarks>
    private void LogSkippedRecord(PersistedMessage persisted, Exception ex)
    {
        if (ex is UnknownMessageTypeDiscriminatorException unknownType)
        {
            Logger.LogWarning(
                ex,
                "Skipping persisted record {RecordId} for thread {ThreadId}: unknown message type "
                    + "{TypeDiscriminator}. The record was written by a newer binary than this one "
                    + "(schema mismatch, not corruption)",
                persisted.Id,
                ThreadId,
                unknownType.TypeDiscriminator
            );
            return;
        }

        Logger.LogWarning(
            ex,
            "Skipping corrupt persisted record {RecordId} for thread {ThreadId} during recovery",
            persisted.Id,
            ThreadId
        );
    }

    /// <summary>
    /// Marks conversation-history recovery as already satisfied so <see cref="RunAsync"/> will NOT
    /// auto-recover persisted messages for this thread on startup. Use for a FRESH run that must begin
    /// with empty context even when a prior run persisted messages under the same thread id — e.g. a
    /// StartWorkflowAgent controller launch whose caller-chosen workflow id collides with an earlier
    /// run's thread in a shared conversation store. The deliberate resume path calls
    /// <see cref="RecoverAsync"/> instead (which also sets this flag). Idempotent; call BEFORE
    /// <see cref="RunAsync"/>.
    /// </summary>
    public void SuppressHistoryRecovery() => _historyRecovered = true;

    /// <summary>
    /// Called from <see cref="RecoverAsync"/> after history has been restored from the store.
    /// Override to rebuild any in-memory state derived from history (e.g., a deferred-tool
    /// registry on the loop).
    /// </summary>
    /// <param name="messages">The full restored conversation history, in load order.</param>
    /// <param name="ct">Cancellation token.</param>
    protected virtual Task OnHistoryRestoredAsync(IReadOnlyList<IMessage> messages, CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// The metadata the latest <see cref="RecoverAsync"/> loaded, or null before any recovery found
    /// some. Set before <see cref="OnHistoryRestoredAsync"/> and <see cref="OnThreadRecoveredAsync"/> run.
    /// </summary>
    protected ThreadMetadata? RecoveredMetadata { get; private set; }

    /// <summary>
    /// Called from <see cref="RecoverAsync"/> exactly once per recovery attempt, after metadata
    /// has been loaded — regardless of whether any message rows exist for this thread. Some
    /// recoverable state (e.g. notify_waits) is persisted separately from message history, keyed
    /// only by thread, so it must not be gated on <c>persistedMessages.Count &gt; 0</c>. Override
    /// to restore that kind of state. Runs after <see cref="OnHistoryRestoredAsync"/> when
    /// messages exist, or in its place when there are none.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <see cref="RecoveredMetadata"/> holds the metadata this recovery loaded. Read it instead of
    /// loading again: a second read can fail after the first succeeded.
    /// </remarks>
    protected virtual Task OnThreadRecoveredAsync(CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Called on every start of <see cref="RunAsync"/>, after history recovery and before the loop is
    /// ready, with the run's own token. History recovery runs once per loop, so a start cancelled during
    /// it does not recover again; override this to finish recovery work such a start left undone.
    /// </summary>
    /// <param name="ct">The run's token; <see cref="StopAsync"/> cancels it.</param>
    protected virtual Task OnRunStartingAsync(CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    #endregion

    #region Input API

    /// <summary>
    /// Direct access to the input channel reader for implementations that need push-based notification.
    /// </summary>
    protected ChannelReader<QueuedInput> InputReader => _inputChannel.Reader;

    /// <summary>
    /// Number of queued input batches that have arrived but not yet been assigned to a run. This is
    /// what <see cref="RunCompletedMessage.PendingMessageCount"/> reports, and consumers act on it:
    /// <c>SubAgentManager</c> treats a completion with pending input as NON-terminal and therefore
    /// does NOT dispose the sub-agent's owned provider agent, because the loop is about to start a
    /// follow-on run through that same provider. Reporting 0 while input is queued disposes the
    /// provider out from under the next run (its first request throws
    /// <see cref="ObjectDisposedException"/> on the underlying <c>HttpClient</c>).
    /// </summary>
    protected int PendingInputCount => _inputChannel.Reader.CanCount ? _inputChannel.Reader.Count : 0;

    /// <summary>
    /// Queued input a run would act on, not yet drained: <see cref="PendingInputCount"/> without the
    /// loop's own wake sentinel (or any other <see cref="QueuedInput.Resume"/> entry). Recorded by the
    /// same <c>SignalIfRealInput</c> call that signals <see cref="HasRealInputQueued"/>; the two are
    /// separate state and can briefly disagree.
    /// </summary>
    /// <remarks>
    /// Can briefly UNDERcount: an input is recorded just after its channel write, so a read between the
    /// two misses it. That reads exactly like the input landing just after the count was taken, which
    /// every consumer already has to handle. Read from the loop's own completion paths it does not
    /// overcount, because those never run alongside the loop's drain; a reader on another thread can
    /// briefly count an input the drain has taken but not yet retired. <c>SubAgentManager</c> does not rely on
    /// this count alone to keep a provider alive: it re-reads the live channel through
    /// <c>MultiTurnAgentLoop.HasPendingLoopWork</c> after the completion arrives. The record cannot come
    /// first: a peek waiter would then end its wait on an input whose parked write may still fail.
    /// </remarks>
    protected int PendingRealInputCount
    {
        get
        {
            lock (_stateLock)
            {
                return _pendingRealInputs.Count;
            }
        }
    }

    /// <summary>
    /// Whether input a run would actually act on is queued right now.
    /// </summary>
    /// <remarks>
    /// <b>Not <see cref="PendingInputCount"/> <c>&gt; 0</c>.</b> That counts everything on the channel,
    /// including the loop's own wake sentinel — an entry with <see cref="QueuedInput.Resume"/> set and
    /// no messages, written only to break the input wait. A sentinel is not an interruption, and a
    /// caller that treats it as one stops waiting for a reason that never happened. The distinction
    /// exists at the <em>write</em> site and nowhere else, which is why this is signalled there.
    /// </remarks>
    internal bool HasRealInputQueued
    {
        get
        {
            lock (_stateLock)
            {
                return _realInputSignal.Task.IsCompleted;
            }
        }
    }

    /// <summary>
    /// Completes when input a run would act on arrives — a human turn, a peer agent's message, a
    /// notification, a trigger injection — and never for the loop's own wake sentinel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <see cref="Task"/> of its own rather than a <see cref="CancellationToken"/> on purpose. A
    /// blocking tool that waits on this has to be able to tell "my wait was interrupted" from "my wait
    /// was cancelled" from "the agent is going away", and folding the first into a token makes the
    /// three indistinguishable at the catch site. A timeout's
    /// <see cref="OperationCanceledException"/> has orphaned work here before.
    /// </para>
    /// <para>
    /// <paramref name="ct"/> cancels the <em>waiting</em>, not the signal; the returned task faults
    /// with <see cref="OperationCanceledException"/> in that case, which is the distinction above.
    /// </para>
    /// </remarks>
    internal Task WaitForRealInputAsync(CancellationToken ct)
    {
        // Cancellation wins over an already-set signal: Task.WaitAsync on a completed task ignores its
        // token, which would let a cancelled wait report an interruption instead of the cancellation the
        // caller has to distinguish.
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled(ct);
        }

        Task signal;
        lock (_stateLock)
        {
            signal = _realInputSignal.Task;
        }

        return signal.WaitAsync(ct);
    }

    /// <summary>
    /// Announces that <paramref name="queued"/> is real input. Called from every enqueue path, and
    /// gated on <see cref="QueuedInput.Resume"/> being null at the write — the one place the sentinel
    /// is still distinguishable.
    /// </summary>
    private void SignalIfRealInput(QueuedInput queued)
    {
        if (queued.Resume != null)
        {
            return;
        }

        BeforeRecordingRealInputForTest?.Invoke(queued);

        TaskCompletionSource signal;
        TaskCompletionSource arrival;
        lock (_stateLock)
        {
            signal = _realInputSignal;
            if (!_drainedBeforeRecorded.Remove(queued))
            {
                _pendingRealInputs.Add(queued);
            }

            // Swap first, complete second. A waiter captured the OLD source under the lock together
            // with its scan of the list, so completing it after the swap wakes exactly the waiters
            // that have not yet seen this entry, and the next write already has a fresh source to
            // wake the ones that are about to look again.
            arrival = _inputArrival;
            _inputArrival = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _ = signal.TrySetResult();
        _ = arrival.TrySetResult();
    }

    /// <summary>
    /// Completes with the first queued input <paramref name="wakes"/> accepts — including one that was
    /// already waiting when the call was made — and keeps waiting through every input it does not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a PEEK. The input is left on the channel for the run loop to drain and act on, which is
    /// what makes it safe for a blocking tool to end its wait on: the tool reports that it stopped,
    /// the turn ends, and the loop then processes the very input that stopped it. Consuming it here
    /// would make the tool responsible for delivering it, and a tool that returns an error would lose
    /// it outright.
    /// </para>
    /// <para>
    /// The already-queued case is not an optimization. A tool handler runs INSIDE a turn, so anything
    /// that arrived between the turn starting and the handler blocking is sitting on the channel with
    /// its arrival signal long since fired; a waiter that only listened for the NEXT arrival would
    /// block on input the agent is already holding.
    /// </para>
    /// <para>
    /// <paramref name="wakes"/> is evaluated outside the lock, over a snapshot: it is caller-supplied
    /// and may do anything, and the write path takes the same lock. Re-scanning the whole list each
    /// time rather than tracking a cursor is deliberate — the list is short (it is the undrained tail
    /// of a bounded channel) and a cursor would have to be rebased every time a drain removed entries.
    /// </para>
    /// </remarks>
    /// <param name="wakes">Decides whether an input is one this caller stops for.</param>
    /// <param name="ct">Cancels the waiting, not the input.</param>
    /// <returns>The matching input, left queued.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> fired first.</exception>
    internal async Task<QueuedInput> WaitForMatchingInputAsync(Func<QueuedInput, bool> wakes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wakes);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            QueuedInput[] pending;
            Task arrival;
            lock (_stateLock)
            {
                pending = [.. _pendingRealInputs];
                arrival = _inputArrival.Task;
            }

            foreach (var queued in pending)
            {
                if (wakes(queued))
                {
                    return queued;
                }
            }

            await arrival.WaitAsync(ct);
        }
    }

    /// <summary>
    /// Posts a pre-built <see cref="QueuedInput"/> directly to the input channel, preserving
    /// any non-default fields (including <see cref="QueuedInput.Resume"/>). Used by
    /// <c>MultiTurnAgentLoop</c> to enqueue internal resume sentinels for deferred-tool
    /// auto-resume; not for general user input — use <see cref="SendAsync(UserInput, CancellationToken)"/>
    /// for that.
    /// </summary>
    protected ValueTask EnqueueRawAsync(QueuedInput queuedInput, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(queuedInput);
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        if (_inputChannel.Writer.TryWrite(queuedInput))
        {
            SignalIfRealInput(queuedInput);
            return ValueTask.CompletedTask;
        }

        return WriteThenSignalAsync();

        async ValueTask WriteThenSignalAsync()
        {
            await _inputChannel.Writer.WriteAsync(queuedInput, ct);
            SignalIfRealInput(queuedInput);
        }
    }

    /// <summary>
    /// Non-blocking counterpart to <see cref="EnqueueRawAsync"/>: attempts to post a pre-built
    /// <see cref="QueuedInput"/> onto the input channel without ever awaiting a full channel.
    /// Used by <c>MultiTurnAgentLoop</c> for restart-recovery notify delivery
    /// (<see cref="AchieveAi.LmDotnetTools.LmMultiTurn.Triggers.TriggerRuntime.RestoreNotifyWaitsAsync"/>),
    /// which can run before the run loop starts reading — blocking there would deadlock startup.
    /// </summary>
    /// <returns>True if the input was accepted into the channel; false if the channel is currently
    /// full (the caller must not treat the input as delivered).</returns>
    protected bool TryEnqueueRaw(QueuedInput queuedInput)
    {
        ArgumentNullException.ThrowIfNull(queuedInput);
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        if (!_inputChannel.Writer.TryWrite(queuedInput))
        {
            return false;
        }

        SignalIfRealInput(queuedInput);
        return true;
    }

    /// <summary>
    /// Throws <see cref="ObjectDisposedException"/> if the agent has been disposed. Public API
    /// methods on subclasses (e.g., <c>MultiTurnAgentLoop.ResolveToolCallAsync</c>) call this
    /// to fail fast instead of mutating disposed state.
    /// </summary>
    protected void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }

    /// <summary>Whether disposal has started; the non-throwing form of <see cref="ThrowIfDisposed"/>.</summary>
    protected bool IsDisposed => _isDisposed;

    /// <summary>
    /// Convenience method to drain all currently available inputs from the queue.
    /// Non-blocking - returns immediately with whatever is currently available.
    /// </summary>
    /// <param name="inputs">The drained inputs</param>
    /// <returns>True if any inputs were drained, false if queue was empty</returns>
    protected bool TryDrainInputs(out List<QueuedInput> inputs)
    {
        // Re-arm BEFORE the drain, never after. A write that lands between the two sets the NEW
        // source, so the worst this ordering can produce is a spurious wake for input this drain also
        // took — and a waiter re-checks. Re-arming afterwards would instead discard the signal for an
        // input that arrived mid-drain and was not taken, which is a wait that never ends.
        lock (_stateLock)
        {
            if (_realInputSignal.Task.IsCompleted)
            {
                _realInputSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        inputs = [];
        while (_inputChannel.Reader.TryRead(out var item))
        {
            inputs.Add(item);
        }

        // Retire exactly what this drain took, by reference. Clearing the list wholesale would also
        // discard an input written between the re-arm above and the loop below — one this drain did
        // NOT take — and a waiter would then never be told about it. Reference identity, not record
        // equality: two inputs carrying the same messages are still two inputs.
        if (inputs.Count > 0)
        {
            lock (_stateLock)
            {
                foreach (var taken in inputs)
                {
                    var retired = false;
                    for (var i = 0; i < _pendingRealInputs.Count; i++)
                    {
                        if (ReferenceEquals(_pendingRealInputs[i], taken))
                        {
                            _pendingRealInputs.RemoveAt(i);
                            retired = true;
                            break;
                        }
                    }

                    if (!retired && taken.Resume == null)
                    {
                        _ = _drainedBeforeRecorded.Add(taken);
                    }
                }
            }
        }

        if (inputs.Count > 1)
        {
            Logger.LogInformation("Drained {Count} inputs from queue", inputs.Count);
        }

        return inputs.Count > 0;
    }

    // A batch taken from the channel but not yet in history. Kept across Stop/Run so a stop between
    // the drain and the append (the awaits in StartRunAsync) cannot drop it (#856, #877-#879). The
    // loop task owns the batch; observers only read the atomically published reference.
    private QueuedInput[] _retainedInputs = [];

    /// <summary>Inputs taken from the queue that have not reached history yet.</summary>
    protected IReadOnlyList<QueuedInput> RetainedInputs => Volatile.Read(ref _retainedInputs);

    /// <summary>How many taken inputs are still waiting to reach history.</summary>
    protected int RetainedInputCount => RetainedInputs.Count;

    /// <summary>
    /// Holds <paramref name="inputs"/> until <see cref="ReleaseRetainedInputs"/>, so a stop before they
    /// reach history leaves them for the next run.
    /// </summary>
    /// <exception cref="InvalidOperationException">A held batch has not reached history yet.</exception>
    protected void RetainInputs(IReadOnlyList<QueuedInput> inputs)
    {
        // Overwriting a held batch would drop it, which is the loss this field exists to prevent.
        if (RetainedInputCount > 0)
        {
            throw new InvalidOperationException("A taken input batch is still waiting to reach history");
        }

        Volatile.Write(ref _retainedInputs, [.. inputs]);
    }

    /// <summary>Ends the hold once the held inputs are in history.</summary>
    protected void ReleaseRetainedInputs() => Volatile.Write(ref _retainedInputs, []);

    /// <summary>
    /// The next batch a run should take: a batch a stop left held, or else whatever the channel has once
    /// it has something, now held. Null when the channel is completed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The held batch comes first and without waiting: after a restart the channel may be empty, and the
    /// held batch is older than anything on it.
    /// </para>
    /// <para>
    /// The caller must release the batch once it is in history: call
    /// <c>AppendRetainedInputsToHistory</c>, or append the whole batch and then call
    /// <see cref="ReleaseRetainedInputs"/>. Until then every call returns this same batch. On cancellation
    /// or a failure before the append, leave it held so the next run can retry it.
    /// </para>
    /// </remarks>
    protected async Task<List<QueuedInput>?> TakeNextInputBatchAsync(CancellationToken ct)
    {
        if (RetainedInputCount > 0)
        {
            return [.. RetainedInputs];
        }

        if (!await InputReader.WaitToReadAsync(ct))
        {
            return null;
        }

        _ = TryDrainInputs(out var batch);
        if (batch.Count > 0)
        {
            RetainInputs(batch);
        }

        return batch;
    }

    /// <summary>
    /// Adds every held input's messages to history, then ends the hold. Synchronous, so a stop cannot
    /// land part-way and append the first messages twice on restart.
    /// </summary>
    protected void AppendRetainedInputsToHistory()
    {
        foreach (var input in RetainedInputs)
        {
            foreach (var message in input.Input.Messages)
            {
                AddToHistory(message);
            }
        }

        ReleaseRetainedInputs();
    }

    /// <inheritdoc />
    public virtual ValueTask<SendReceipt> SendAsync(
        List<IMessage> messages,
        string? inputId = null,
        string? parentRunId = null,
        CancellationToken ct = default
    ) => SendAsync(new UserInput(messages, inputId, parentRunId), ct);

    /// <summary>
    /// <see cref="SendAsync(List{IMessage}, string?, string?, CancellationToken)"/> over a full
    /// <see cref="UserInput"/>, so per-input flags (notably
    /// <see cref="UserInput.SuppressSubAgentSpawning"/>) reach the run instead of being rebuilt away.
    /// </summary>
    public virtual ValueTask<SendReceipt> SendAsync(UserInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        // First, so a refused input was never announced and there is nothing to withdraw (#1038).
        ThrowIfStoreBackloggedForNewInput(input);

        var inputId = input.InputId;
        var receiptId = inputId ?? Guid.NewGuid().ToString("N");
        var queuedAt = DateTimeOffset.UtcNow;
        var suppressed = WillSuppressSpawning(input);

        // Announce the acceptance BEFORE the enqueue, for the same reason the durable write in
        // TrySendAsync happens first: reporting afterwards leaves a window in which the input is
        // already in the channel and no host knows it — the hole this closes, only narrower. A
        // throwing observer therefore fails the send with nothing queued (see the property's remarks).
        if (InputAcceptanceObserver?.OnInputAccepted(ThreadId, receiptId, this) == false)
        {
            // The observer holds a different agent for this conversation, so it will never see this
            // turn. Enqueuing anyway is the silent loss the refusal exists to prevent: the input would
            // sit in a channel belonging to an agent already being replaced. Nothing was queued and
            // (unlike TrySendAsync) nothing durable was written, so there is nothing to roll back.
            throw new InputAcceptanceRefusedException(ThreadId, receiptId);
        }

        var queued = new QueuedInput(input, receiptId, queuedAt);

        // Fire-and-forget write to channel (non-blocking if not full)
        if (!_inputChannel.Writer.TryWrite(queued))
        {
            // Channel is full - this shouldn't happen often with Wait mode
            // but we use TryWrite to avoid blocking the caller
            Logger.LogWarning("Input channel full, message queued with backpressure");
            return new ValueTask<SendReceipt>(WriteWithBackpressureAsync());

            async Task<SendReceipt> WriteWithBackpressureAsync()
            {
                try
                {
                    await _inputChannel.Writer.WriteAsync(queued, ct);
                }
                catch
                {
                    // The mirror of TrySendAsync's refused-enqueue rollback, for the exit this path
                    // has and that one does not. A full channel does not refuse here, it parks — and
                    // that await can still fail (a cancelled token, or a channel completed by
                    // disposal underneath the waiter). The accept was announced before the TryWrite,
                    // so leaving the report standing here leaves an id nothing can ever retire: no
                    // run will name an input the agent never received, and the conversation reads
                    // busy until the host's grace expires.
                    //
                    // Unlike TrySendAsync there is no durable accepted-input write on this path
                    // (SendAsync does not touch RunLedgerStore), so this withdrawal IS the whole
                    // rollback rather than half of it. A throwing observer surfaces here in place of
                    // the write failure; both are failures of the same send with nothing queued, so
                    // what the caller must do about it is the same.
                    InputAcceptanceObserver?.OnInputAcceptanceRescinded(ThreadId, receiptId, this);
                    throw;
                }

                SignalIfRealInput(queued);
                return new SendReceipt(receiptId, inputId, queuedAt, SpawningSuppressed: suppressed);
            }
        }

        SignalIfRealInput(queued);
        Logger.LogDebug("Message queued. ReceiptId: {ReceiptId}, InputId: {InputId}", receiptId, inputId);

        return ValueTask.FromResult(new SendReceipt(receiptId, inputId, queuedAt, SpawningSuppressed: suppressed));
    }

    /// <inheritdoc />
    public virtual ValueTask<SendReceipt?> TrySendAsync(
        List<IMessage> messages,
        string? inputId = null,
        string? parentRunId = null,
        CancellationToken ct = default
    ) => TrySendAsync(new UserInput(messages, inputId, parentRunId), ct);

    /// <summary>
    /// Whether THIS agent will actually ENFORCE <see cref="UserInput.SuppressSubAgentSpawning"/> on the run
    /// that consumes an accepted input. It gates <see cref="SendReceipt.SpawningSuppressed"/>, which a host
    /// relays to a caller as a guarantee — so the base reports <c>false</c>: it has no spawn machinery to
    /// police, and an agent that merely accepts the flag must never let a receipt claim the guarantee.
    /// <para>
    /// Public because a host must be able to check it BEFORE enqueuing: declaring
    /// <see cref="SubAgents.ISpawnSuppressingAgent"/> only proves the type accepts a
    /// <see cref="UserInput"/>, and rejecting after the message is already queued would leave an
    /// unsuppressed input in the channel.
    /// </para>
    /// </summary>
    public virtual bool EnforcesSpawnSuppression => false;

    /// <summary>
    /// The value a receipt reports for <paramref name="input"/>. It states ENFORCEMENT, never the request: a
    /// caller reading it needs to know whether the run that consumes this input will genuinely be unable to
    /// spawn, and echoing the flag back would let an agent that ignores it advertise a guarantee nothing is
    /// keeping. Shared by both send paths so the two cannot drift apart.
    /// </summary>
    private bool WillSuppressSpawning(UserInput input) => input.SuppressSubAgentSpawning && EnforcesSpawnSuppression;

    /// <summary>
    /// <see cref="TrySendAsync(List{IMessage}, string?, string?, CancellationToken)"/> over a full
    /// <see cref="UserInput"/>. This is the single enqueue path, so per-input flags — notably
    /// <see cref="UserInput.SuppressSubAgentSpawning"/> — survive as far as the run that consumes them
    /// instead of being rebuilt away from a message list.
    /// </summary>
    public virtual async ValueTask<SendReceipt?> TrySendAsync(UserInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        // Before the durable accepted-input record and the announcement, so a refused input leaves neither
        // behind (#1038). Thrown rather than returned as null: null means the input channel is full and a retry
        // can succeed at once, while this lasts until the store has caught up.
        ThrowIfStoreBackloggedForNewInput(input);

        var inputId = input.InputId;
        var receiptId = inputId ?? Guid.NewGuid().ToString("N");
        var queuedAt = DateTimeOffset.UtcNow;

        if (RunLedgerStore != null)
        {
            // Noted BEFORE the durable write, so a reconciliation whose read can see the record is
            // guaranteed to see that this instance owns it (see _acceptedBeforeReconcile).
            lock (_ownAcceptsLock)
            {
                _ = _acceptedBeforeReconcile?.Add(receiptId);
            }

            // Persist acceptance BEFORE attempting to enqueue. A store failure here propagates
            // to the caller (surfaces as an HTTP 500) with no channel write attempted, so an
            // accepted-input record is never left dangling without a corresponding enqueue
            // attempt — see plan-comment-v5.md Approach, TrySendAsync ordering.
            await RunLedgerStore.RecordAcceptedInputAsync(ThreadId, receiptId, queuedAt, ct);
        }

        // AFTER the durable write and BEFORE the enqueue. After, because a store failure means the
        // input was never accepted by anyone, so there is nothing to announce and nothing to
        // withdraw. Before, because an in-memory host that learns of the accept only once the input
        // is already queued has the same hole this closes.
        if (InputAcceptanceObserver?.OnInputAccepted(ThreadId, receiptId, this) == false)
        {
            // Same refusal as SendAsync's, with the durable half rolled back first: the record was
            // written before the report, and a caller polling by inputId must not find an acceptance
            // for a turn that was never queued and never will be.
            if (RunLedgerStore != null)
            {
                await RunLedgerStore.RemoveAcceptedInputAsync(ThreadId, receiptId, ct);
            }

            // Thrown rather than returned as null. Null on this method means "the channel is full,
            // try this agent again"; a refusal means the opposite — this agent is finished, and the
            // retry has to be resolved to the conversation's current one.
            throw new InputAcceptanceRefusedException(ThreadId, receiptId);
        }

        var queued = new QueuedInput(input, receiptId, queuedAt);

        if (!_inputChannel.Writer.TryWrite(queued))
        {
            Logger.LogWarning("Input channel full, rejecting TrySendAsync. ReceiptId: {ReceiptId}", receiptId);

            // Withdraw the announcement for the same reason the durable record is rolled back below:
            // no run will ever name an input the agent never received, so an announcement left
            // standing here is an id nothing can retire until the host's grace expires.
            InputAcceptanceObserver?.OnInputAcceptanceRescinded(ThreadId, receiptId, this);

            if (RunLedgerStore != null)
            {
                // Roll back the acceptance record: the input was never actually queued, so a
                // caller polling by inputId must not see it as durably accepted.
                await RunLedgerStore.RemoveAcceptedInputAsync(ThreadId, receiptId, ct);
            }

            return null;
        }

        SignalIfRealInput(queued);
        Logger.LogDebug(
            "Message queued via TrySendAsync. ReceiptId: {ReceiptId}, InputId: {InputId}",
            receiptId,
            inputId
        );

        return new SendReceipt(receiptId, inputId, queuedAt, SpawningSuppressed: WillSuppressSpawning(input));
    }

    /// <inheritdoc />
    public virtual async IAsyncEnumerable<IMessage> ExecuteRunAsync(
        UserInput userInput,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(userInput);
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        // Subscribe first to ensure we don't miss any messages
        var subscriberId = Guid.NewGuid().ToString("N");
        var outputChannel = Channel.CreateBounded<IMessage>(
            new BoundedChannelOptions(_outputChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            }
        );

        var subscriber = new Subscriber { Channel = outputChannel };
        lock (_replayLock)
        {
            // Same admission gate as SubscribeAsync: registering behind disposal's teardown drain
            // would strand this run on a channel nobody will complete.
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (!_outputSubscribers.TryAdd(subscriberId, subscriber))
            {
                throw new InvalidOperationException("Failed to create subscriber for ExecuteRun");
            }
        }

        try
        {
            // Send the input and get receipt (non-blocking)
            var receipt = await SendAsync(userInput, ct);
            var receiptId = receipt.ReceiptId;

            Logger.LogDebug("ExecuteRun queued. ReceiptId: {ReceiptId}", receiptId);

            // Receipt-id correlation is the primary signal. The deferred fallback below
            // only engages when an implementation publishes a RunCompletedMessage for a
            // run whose RunAssignmentMessage we observed but did NOT list our receipt
            // (a publisher bug — the concrete production case is a Claude dequeue
            // heuristic that misses, leaving the receipt-correlated assignment never
            // emitted).
            string? targetRunId = null;
            string? pendingFallbackRunId = null;
            var observedAssignmentRunIds = new HashSet<string>(StringComparer.Ordinal);

            // Yield messages until run completes. We use a manual read loop instead of
            // ReadAllAsync because the deferred-fallback path needs a grace period to
            // distinguish "prior in-flight run completed and our run is about to start"
            // (a new RunAssignmentMessage will arrive shortly — abort the fallback)
            // from "publisher bug on our actual run" (no further messages come — fire
            // the fallback). Without this, an immediate fallback on completion would
            // race-terminate the iterator before the caller's run executes.
            while (true)
            {
                bool hasMessage;
                if (pendingFallbackRunId != null)
                {
                    using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    graceCts.CancelAfter(FallbackGracePeriod);
                    try
                    {
                        hasMessage = await outputChannel.Reader.WaitToReadAsync(graceCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Grace period elapsed without any further activity — the
                        // pending completion is the terminal one. Fire fallback.
                        Logger.LogWarning(
                            "ExecuteRun terminating on RunId {RunId} via deferred fallback — receipt {ReceiptId} was never observed in a RunAssignmentMessage and no further messages arrived within {GraceMs}ms. "
                                + "This indicates the implementation did not publish a receipt-correlated assignment for this run.",
                            pendingFallbackRunId,
                            receiptId,
                            (int)FallbackGracePeriod.TotalMilliseconds
                        );
                        yield break;
                    }
                }
                else
                {
                    hasMessage = await outputChannel.Reader.WaitToReadAsync(ct);
                }

                if (!hasMessage)
                {
                    // Channel completed. An ordinary completion and a slow-consumer eviction look
                    // identical here, so a silent exit would report a run this caller only partly
                    // received as one that finished. Surface the reserved recovery control (set only
                    // by PublishToSubscriber's eviction path) as the terminal message instead.
                    if (subscriber.RecoveryControl.Task.IsCompletedSuccessfully)
                    {
                        yield return subscriber.RecoveryControl.Task.Result;
                    }

                    yield break;
                }

                while (outputChannel.Reader.TryRead(out var msg))
                {
                    yield return msg;

                    if (msg is RunAssignmentMessage assignment)
                    {
                        var runId = assignment.Assignment.RunId;
                        if (!string.IsNullOrEmpty(runId))
                        {
                            _ = observedAssignmentRunIds.Add(runId);
                        }

                        // A new assignment arrived — any pending fallback was for an
                        // earlier run, not ours. Clear it.
                        pendingFallbackRunId = null;

                        if (assignment.Assignment.InputIds?.Contains(receiptId) == true)
                        {
                            targetRunId = runId;
                            Logger.LogDebug("ExecuteRun assigned to RunId: {RunId}", targetRunId);
                        }
                    }

                    if (msg is RunCompletedMessage completed && !string.IsNullOrEmpty(completed.CompletedRunId))
                    {
                        // Primary: receipt-correlated match — exit immediately.
                        if (targetRunId != null && completed.CompletedRunId == targetRunId)
                        {
                            Logger.LogDebug("ExecuteRun completed for RunId: {RunId}", targetRunId);
                            yield break;
                        }

                        // Defer: receipt-id correlation never fired, and this completion
                        // is for a run whose assignment we observed since subscribing.
                        // We don't break yet — a subsequent RunAssignmentMessage would
                        // indicate this completion belonged to an earlier run, not ours.
                        if (targetRunId == null && observedAssignmentRunIds.Contains(completed.CompletedRunId))
                        {
                            pendingFallbackRunId = completed.CompletedRunId;
                        }
                    }
                }
            }
        }
        finally
        {
            // Clean up subscriber
            if (_outputSubscribers.TryRemove(subscriberId, out var removed))
            {
                _ = removed.Channel.Writer.TryComplete();
            }
        }
    }

    #endregion

    #region Output API

    /// <summary>
    /// Per-subscriber fan-out state. Tracks the bounded output channel alongside the run/generation
    /// identity of the last message actually DELIVERED to this subscriber (see
    /// <see cref="PublishToSubscriber"/>), plus a reserved terminal recovery
    /// control. <see cref="RecoveryControl"/> is completed ONLY when <see cref="PublishToSubscriber"/>
    /// drops this subscriber for being too slow - never on an ordinary unsubscribe (this class's own
    /// <see cref="SubscribeAsync(CancellationToken)"/> cleanup) or on agent disposal (<see cref="DisposeAsync"/>) - so a
    /// terminal <see cref="StreamRecoveryMessage"/> stays observable even though the bounded
    /// <see cref="Channel"/> it was dropped from is, by definition, full.
    /// </summary>
    private sealed class Subscriber
    {
        public required Channel<IMessage> Channel { get; init; }

        public bool JoinedOnly { get; init; }

        /// <summary>
        /// Guards the write-then-record step in <see cref="PublishToSubscriber"/>. Two publishers
        /// writing to the same subscriber concurrently must not interleave "write B" between
        /// "write A" and "record A", or the recorded resume point can name an older message than
        /// the one actually delivered last.
        /// </summary>
        public object SyncRoot { get; } = new();

        /// <summary>Run/generation of the last message this subscriber ACTUALLY received.</summary>
        public DeliveredIdentity Identity { get; set; }

        public TaskCompletionSource<StreamRecoveryMessage> RecoveryControl { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// The run/generation pair a subscriber is caught up on. Advanced as one unit so the pair is
    /// always an identity that genuinely occurred, never a mix of two runs' identifiers.
    /// </summary>
    private readonly record struct DeliveredIdentity(string? RunId, string? GenerationId)
    {
        /// <summary>
        /// Folds a just-delivered message into the pair. A message that moves this subscriber onto a
        /// DIFFERENT run adopts that run's generation wholesale — including "none" — rather than
        /// inheriting the previous run's, which would fabricate a pair that never existed. Within one
        /// run, ids are merged forward: several message kinds omit one or both (e.g. a finalized
        /// tool_call arrives without a RunId), and a null must not erase an already-known value.
        /// </summary>
        public DeliveredIdentity Advance(IMessage message) =>
            message.RunId != null && !string.Equals(message.RunId, RunId, StringComparison.Ordinal)
                ? new DeliveredIdentity(message.RunId, message.GenerationId)
                : this with
                {
                    GenerationId = message.GenerationId ?? GenerationId,
                };
    }

    /// <inheritdoc />
    public IAsyncEnumerable<IMessage> SubscribeAsync(CancellationToken ct = default) =>
        SubscribeAsync(SubscribeOptions.Default, ct);

    /// <inheritdoc />
    public async IAsyncEnumerable<IMessage> SubscribeAsync(
        SubscribeOptions options,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        var subscriberId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateBounded<IMessage>(
            new BoundedChannelOptions(_outputChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            }
        );

        // Atomically register this subscriber AND snapshot the in-flight run's buffered messages,
        // so a message published concurrently is delivered EITHER via this replay snapshot OR via
        // the live channel below — never both, never neither. See `_replayLock` remarks.
        var subscriber = new Subscriber { Channel = channel, JoinedOnly = options.JoinedOnly };
        var replayState = options.JoinedOnly ? _joinedReplay : _defaultReplay;
        IReadOnlyList<IMessage> replay;
        StreamRecoveryMessage? truncationAdvisory = null;
        lock (_replayLock)
        {
            // Admission is gated under the SAME lock DisposeAsync marks itself with, so a subscriber
            // can never register behind disposal's teardown drain and be left waiting forever on a
            // channel nobody will complete.
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (replayState.RunActive && replayState.Truncated)
            {
                // The buffer no longer covers the whole run, and a client cannot tell a partial
                // replay from a complete one. Withhold it entirely and advise THIS subscription to
                // resync from authoritative history — every subscription, for itself. The advisory is
                // a LEADING frame, not a terminal one: only the run's already-published PREFIX is
                // missing, so the subscriber is still registered below and goes on to receive the live
                // tail. That is what keeps advising everyone loop-free — no consumer has to reconnect
                // in order to keep following the run, and so no consumer can be advised again by the
                // reconnection landing on the same still-truncated buffer.
                replay = [];
                truncationAdvisory = new StreamRecoveryMessage(
                    ThreadId,
                    replayState.RunId,
                    replayState.GenerationId,
                    StreamRecoveryReason.ReplayTruncated
                );
            }
            else
            {
                replay = replayState.RunActive && replayState.Buffer.Count > 0 ? [.. replayState.Buffer] : [];
            }

            // A replayed message is delivered as surely as a live one — the loop below yields the whole
            // snapshot (or the advisory that stands in for it) before it ever reads the channel, even for
            // a subscriber that is dropped straight afterwards — so it must advance the delivery cursor
            // too. Seeding it HERE, inside the same critical section that registers the subscriber, is
            // what keeps the cursor monotonic: a publisher snapshots `_outputSubscribers` under this same
            // lock, so it either misses this subscriber entirely or sees it already seeded, and can only
            // move the cursor forward from there. Advancing it from the yield loop instead would race
            // live writes that have already moved it past the (strictly older) snapshot.
            // `SyncRoot` is deliberately NOT taken: nothing else can reach this subscriber yet, and
            // nesting it under `_replayLock` would invert the publish path's lock order.
            if (truncationAdvisory is not null)
            {
                subscriber.Identity = subscriber.Identity.Advance(truncationAdvisory);
            }

            foreach (var buffered in replay)
            {
                subscriber.Identity = subscriber.Identity.Advance(buffered);
            }

            _outputSubscribers[subscriberId] = subscriber;
        }

        if (truncationAdvisory is not null)
        {
            Logger.LogWarning(
                "Subscriber {SubscriberId} joined run {RunId} whose replay buffer is truncated; "
                    + "withholding the partial replay and signalling resync.",
                subscriberId,
                truncationAdvisory.RunId
            );
        }

        Logger.LogDebug(
            "Subscriber {SubscriberId} connected (replaying {ReplayCount} in-flight message(s))",
            subscriberId,
            replay.Count
        );

        try
        {
            // Replay the in-flight run's already-published messages first (so a reconnecting client
            // resumes from the start of the live run), then stream subsequent live messages. When the
            // replay was withheld as truncated there is nothing to replay and the advisory takes its
            // place at the head of the stream, ahead of the live tail.
            if (truncationAdvisory is not null)
            {
                ct.ThrowIfCancellationRequested();
                yield return truncationAdvisory;
            }

            foreach (var buffered in replay)
            {
                ct.ThrowIfCancellationRequested();
                yield return buffered;
            }

            await foreach (var message in channel.Reader.ReadAllAsync(ct))
            {
                yield return message;
            }

            // The channel completed without cancellation. If PublishToSubscriber dropped this
            // subscriber for being too slow, its recovery control is already set — surface it
            // as the stream's terminal message so the client can tell "you were disconnected,
            // resync" apart from an ordinary run completion or unsubscribe (which leave it unset).
            if (subscriber.RecoveryControl.Task.IsCompletedSuccessfully)
            {
                yield return subscriber.RecoveryControl.Task.Result;
            }
        }
        finally
        {
            // Cleanup on unsubscribe
            if (_outputSubscribers.TryRemove(subscriberId, out var removed))
            {
                _ = removed.Channel.Writer.TryComplete();
            }

            Logger.LogDebug("Subscriber {SubscriberId} disconnected", subscriberId);
        }
    }

    /// <summary>
    /// Publish a message to all subscribers.
    /// </summary>
    /// <param name="message">The message to publish</param>
    /// <param name="ct">Cancellation token</param>
    protected ValueTask PublishToAllAsync(IMessage message, CancellationToken ct)
    {
        // A replayable reasoning blob is saved for the model. No subscriber can use it.
        if (message is ReasoningMessage { EncryptedOrigin: not null })
        {
            return ValueTask.CompletedTask;
        }

        _ = PublishToModeAsync(message, joinedOnly: false, ct);
        // History content is published to joined subscribers only by its append/replacement.
        // Lifecycle and transient controls have no history entry and pass through once.
        if (
            message is ITransientMessage
            || (!IsHistoryContent(message) && ReplayMessagePolicy.IsCanonicalOrControl(message))
        )
        {
            if (message is RunCompletedMessage)
            {
                // A committed append/replacement must finish joined delivery before completion.
                // Keep the same history -> replay lock order as canonical publication.
                lock (_historyLock)
                {
                    _ = PublishToModeAsync(message, joinedOnly: true, ct);
                }
            }
            else
            {
                _ = PublishToModeAsync(message, joinedOnly: true, ct);
            }
        }

        return ValueTask.CompletedTask;
    }

    // Normalize only the stored copy. Tool execution continues to use the original call index,
    // which is also the source of the default subscriber's result index. Looking backward normally
    // finds this generation's immediately preceding row and also works after history restoration.
    private IMessage NormalizeCanonicalOrder(IMessage message)
    {
        if (
            !TakesPartInOrderFixUp(message)
            || message.GenerationId is not { } generation
            || message.MessageOrderIdx is not { } index
        )
        {
            return message;
        }

        var previous = ConversationHistory.FindLast(m =>
            m.GenerationId == generation && m.MessageOrderIdx.HasValue && TakesPartInOrderFixUp(m)
        );
        return NormalizeCanonicalOrder(message, index, previous?.MessageOrderIdx);
    }

    // A Responses reasoning blob (#769) shares its summary's order and is never shown, so it neither
    // takes an order nor pushes later rows to the next one. Saved order then matches what was streamed.
    private static bool TakesPartInOrderFixUp(IMessage message) =>
        ReplayMessagePolicy.IsCanonicalOrControl(message)
        && message is not ReasoningMessage { EncryptedOrigin: not null };

    private static IMessage NormalizeCanonicalOrder(IMessage message, int index, int? previousOrder)
    {
        if (previousOrder is not { } last || index > last || last == int.MaxValue)
        {
            return message;
        }

        var next = last + 1;
        return message switch
        {
            TextMessage m => m with { MessageOrderIdx = next },
            ReasoningMessage m => m with { MessageOrderIdx = next },
            TextWithCitationsMessage m => m with { MessageOrderIdx = next },
            ToolCallMessage m => m with { MessageOrderIdx = next },
            ToolCallResultMessage m => m with { MessageOrderIdx = next },
            ToolsCallMessage m => m with { MessageOrderIdx = next },
            ToolsCallResultMessage m => m with { MessageOrderIdx = next },
            UsageMessage m => m with { MessageOrderIdx = next },
            _ => message,
        };
    }

    /// <summary>Publishes canonical content while the history lock still establishes append order.</summary>
    private void PublishJoinedHistory(IMessage message)
    {
        if (
            !ReplayMessagePolicy.IsCanonicalOrControl(message)
            || message is ITransientMessage
            || (
                message.Role is Role.User or Role.System
                && message is not ToolCallResultMessage and not ToolsCallResultMessage and not NotifyMessage
            )
        )
        {
            return;
        }

        if (message is ReasoningMessage reasoning)
        {
            if (reasoning.Visibility == ReasoningVisibility.Encrypted || string.IsNullOrEmpty(reasoning.Reasoning))
            {
                return;
            }

            message = new TextMessage
            {
                Text = reasoning.Reasoning,
                IsThinking = true,
                Role = reasoning.Role,
                FromAgent = reasoning.FromAgent,
                GenerationId = reasoning.GenerationId,
                MessageOrderIdx = reasoning.MessageOrderIdx,
                ThreadId = reasoning.ThreadId,
                RunId = reasoning.RunId,
                ParentRunId = reasoning.ParentRunId,
                Metadata = reasoning.Metadata,
            };
        }

        _ = PublishToModeAsync(message, joinedOnly: true, CancellationToken.None);
    }

    private static bool IsHistoryContent(IMessage message) =>
        message
            is TextMessage
                or TextWithCitationsMessage
                or ReasoningMessage
                or ToolCallMessage
                or ToolsCallMessage
                or ToolCallResultMessage
                or ToolsCallResultMessage
                or ToolsCallAggregateMessage
                or UsageMessage
                or ImageMessage
                or CompositeMessage
                or AgentMessage
                or NotifyMessage
                or CompactionCheckpointMessage;

    private ValueTask PublishToModeAsync(IMessage message, bool joinedOnly, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        _ = ct;
        var replayState = joinedOnly ? _joinedReplay : _defaultReplay;
        KeyValuePair<string, Subscriber>[] targets;
        lock (_replayLock)
        {
            // Transient live-only frames (e.g. the conversation usage banner frame) are never buffered: a
            // reconnecting client restores their state from an authoritative source, and buffering them would
            // consume the bounded replay buffer and risk evicting the run's real deltas (#196).
            if (message is not ITransientMessage)
            {
                // Maintain the in-flight run's replay buffer. A RunAssignmentMessage for a NEW run opens a
                // fresh buffer; RunCompletedMessage closes it (after which a joining subscriber must NOT
                // replay it — the client already has completed messages via persisted REST history, so
                // replaying would duplicate). A same-run injection assignment (WasInjected, same RunId — e.g.
                // an out-of-band NotifyMessage folded into the active run) must NOT clear the buffer, or a
                // client reconnecting after the injection would lose the run's earlier deltas. Snapshotting
                // subscribers under the SAME lock SubscribeAsync uses to register + snapshot the buffer
                // guarantees this message reaches each subscriber exactly once (replay XOR live).
                if (message is RunAssignmentMessage ram)
                {
                    var incomingRunId = ram.Assignment?.RunId;
                    if (
                        !replayState.RunActive
                        || !string.Equals(incomingRunId, replayState.RunId, StringComparison.Ordinal)
                    )
                    {
                        replayState.Buffer.Clear();
                        replayState.Bytes = 0;
                        replayState.RunActive = true;
                        replayState.Truncated = false;
                        replayState.RunId = incomingRunId;
                        replayState.GenerationId = ram.Assignment?.GenerationId;
                    }
                }

                if (replayState.RunActive && ReplayMessagePolicy.IsCanonicalOrControl(message))
                {
                    // Admission is checked against the message's own size, not just the running total, so a
                    // single multi-MiB message (e.g. a screenshot tool result) cannot overshoot the cap.
                    var messageBytes = EstimateMessageBytes(message);
                    if (
                        !replayState.Truncated
                        && replayState.Buffer.Count < _maxReplayBufferSize
                        && messageBytes <= _maxReplayBufferBytes - replayState.Bytes
                    )
                    {
                        replayState.Buffer.Add(message);
                        replayState.Bytes += messageBytes;
                    }
                    else if (!replayState.Truncated)
                    {
                        replayState.Truncated = true;
                        Logger.LogWarning(
                            "In-flight replay buffer hit its cap ({CountCap} messages / {ByteCap} bytes); the "
                                + "buffered prefix no longer covers this run, so it is withheld from a client "
                                + "reconnecting mid-run — that client is told to resync from persisted history "
                                + "instead of resuming on a silently partial stream.",
                            _maxReplayBufferSize,
                            _maxReplayBufferBytes
                        );
                    }
                }

                if (message is RunCompletedMessage)
                {
                    replayState.RunActive = false;
                    // Free the buffered run now that it can no longer be replayed (replay is gated on
                    // replayState.RunActive). A subscriber joining after completion uses persisted history.
                    replayState.Buffer.Clear();
                    replayState.Bytes = 0;
                }
            }

            // ConcurrentDictionary.ToArray() is the ONLY safe way to copy this map, and the reason is
            // not style. A collection expression (or List<T>'s IEnumerable constructor) reads
            // ICollection.Count first and calls CopyTo second, each acquiring the dictionary's internal
            // locks separately. A subscriber that unsubscribes between the two — an ordinary client
            // disconnect, and also the slow-subscriber drop below — makes CopyTo write FEWER pairs than
            // the length already committed to, leaving default(KeyValuePair) at the tail: a null
            // Channel that the publish loop then dereferences. ToArray() takes every lock once and
            // sizes the result from what it actually copied, so a torn tail cannot exist.
#pragma warning disable IDE0305 // "Simplify" here means reintroducing the torn-snapshot race above.
            targets = _outputSubscribers.ToArray();
#pragma warning restore IDE0305
        }

        foreach (var (subscriberId, subscriber) in targets)
        {
            if (subscriber.JoinedOnly == joinedOnly)
            {
                PublishToSubscriber(subscriberId, subscriber, message);
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Delivers <paramref name="message"/> to one subscriber WITHOUT ever blocking the publisher.
    /// A bounded per-subscriber channel means a slow/stalled consumer (classically a reconnecting
    /// client still draining the in-flight run's replay buffer) can fill its channel; awaiting the
    /// write there would put that consumer on the live run's hot path and let it backpressure the
    /// active run and every other subscriber. So we write non-blocking and, when
    /// the channel is full, DROP the subscriber: remove it from the fan-out and complete its channel
    /// so its <see cref="SubscribeAsync(CancellationToken)"/> enumerator ends. The client can reconnect; resume replays
    /// the in-flight run from the buffer. A reconnecting replay consumer can therefore never block
    /// <see cref="PublishToAllAsync"/>.
    /// </summary>
    private void PublishToSubscriber(string subscriberId, Subscriber subscriber, IMessage message)
    {
        // Record the run/generation identity ONLY once the message is genuinely in the subscriber's
        // channel, and under that subscriber's own lock so a concurrent publisher cannot interleave
        // between the write and the record. The identity is the resume point stamped on an eventual
        // StreamRecoveryMessage: recording a message that was never delivered would tell the client
        // it is caught up on content it never saw.
        lock (subscriber.SyncRoot)
        {
            // Fast path: succeeds whenever the subscriber is keeping up (the overwhelming common case).
            if (subscriber.Channel.Writer.TryWrite(message))
            {
                subscriber.Identity = subscriber.Identity.Advance(message);
                return;
            }
        }

        if (_outputSubscribers.TryRemove(subscriberId, out var removed))
        {
            DeliveredIdentity identity;
            lock (removed.SyncRoot)
            {
                identity = removed.Identity;
            }

            // Reserve the terminal recovery control BEFORE completing the channel, so it is
            // observable to SubscribeAsync even though the channel it was dropped from is (by
            // definition) full: SubscribeAsync checks this TCS only after its own read loop ends,
            // never by writing into the now-completed channel.
            _ = removed.RecoveryControl.TrySetResult(
                new StreamRecoveryMessage(
                    ThreadId,
                    identity.RunId,
                    identity.GenerationId,
                    StreamRecoveryReason.SlowConsumer
                )
            );
            _ = removed.Channel.Writer.TryComplete();
            Logger.LogWarning(
                "Dropping slow subscriber {SubscriberId}: output channel full at capacity {Capacity}; "
                    + "the live run is not blocked and the client can reconnect to resume.",
                subscriberId,
                _outputChannelCapacity
            );
        }
    }

    /// <summary>
    /// Cheap estimate of the heap a buffered message retains, used only to bound total replay memory
    /// against <c>_maxReplayBufferBytes</c>. Dominated by text-ish payloads (≈2 bytes/char); other
    /// shapes fall back to a small base overhead. Intentionally approximate — it caps memory, it is
    /// not exact accounting, and runs under the replay lock so it must stay allocation-free and O(1)
    /// per message (tool-call args and tool-result content blocks are summed, bounded by their count).
    /// </summary>
    private static long EstimateMessageBytes(IMessage message)
    {
        const long baseOverhead = 128;
        switch (message)
        {
            case TextUpdateMessage t:
                return baseOverhead + ((t.Text?.Length ?? 0) * 2L);
            case TextMessage t:
                return baseOverhead + ((t.Text?.Length ?? 0) * 2L);
            case ToolsCallMessage tc:
            {
                var bytes = baseOverhead;
                if (tc.ToolCalls is { } calls)
                {
                    foreach (var call in calls)
                    {
                        bytes += ((call.FunctionName?.Length ?? 0) + (call.FunctionArgs?.Length ?? 0)) * 2L;
                    }
                }

                return bytes;
            }

            // Tool results can carry base64 screenshots that dwarf any text frame; counting them is what
            // keeps an image-heavy run inside the byte cap instead of at 128 bytes per multi-MiB result.
            case ToolCallResultMessage tr:
            {
                var bytes = baseOverhead + ((tr.Result?.Length ?? 0) * 2L);
                if (tr.ContentBlocks is { } blocks)
                {
                    foreach (var block in blocks)
                    {
                        bytes += block switch
                        {
                            ImageToolResultBlock image => ((image.Data?.Length ?? 0) + (image.MimeType?.Length ?? 0))
                                * 2L,
                            TextToolResultBlock text => (text.Text?.Length ?? 0) * 2L,
                            _ => 0,
                        };
                    }
                }

                return bytes;
            }

            default:
                return baseOverhead;
        }
    }

    #endregion

    #region Lifecycle API

    /// <inheritdoc />
    public Task WaitUntilReadyAsync(CancellationToken ct = default)
    {
        var readiness =
            Volatile.Read(ref _startupReady) ?? throw new InvalidOperationException("RunAsync has not started.");
        return readiness.Task.WaitAsync(ct);
    }

    /// <inheritdoc />
    public async Task RunAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        if (_runTask != null && !_runTask.IsCompleted)
        {
            throw new InvalidOperationException("Loop is already running");
        }

        // Ensure channel exists (recreate if it was completed by previous stop)
        EnsureChannelExists();

        var readiness = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _startupReady, readiness);

        // PUBLISHED BEFORE the pre-loop startup below, not after it (#506). Every step of that
        // startup - history recovery, run-ledger reconciliation, lifecycle reconciliation, usage
        // hydration, OnBeforeRunAsync - reads and WRITES the conversation store, and while these two
        // fields were assigned only afterwards, a StopAsync arriving inside that window found them
        // both null and returned as a no-op. The caller was told the agent had stopped, disposal
        // proceeded, and the startup writes carried on behind it. Assigning here makes the whole run,
        // not merely its loop, the thing StopAsync cancels and then waits for.
        _internalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _runTask = RunCoreAsync(_internalCts.Token, readiness);

        try
        {
            await _runTask;
            if (!readiness.Task.IsCompleted)
            {
                _ = readiness.TrySetException(
                    new InvalidOperationException("Agent loop exited before startup completed.")
                );
            }
        }
        catch (OperationCanceledException)
        {
            _ = readiness.TrySetCanceled();
            throw;
        }
        catch (Exception ex)
        {
            _ = readiness.TrySetException(ex);
            // Some callers only await RunAsync. Observe the signal's exception even
            // when no host waits on it, without changing what later awaiters see.
            _ = readiness.Task.Exception;
            throw;
        }
    }

    /// <summary>
    /// The whole run - pre-loop startup, the loop, and the terminal usage flush - as the single task
    /// <see cref="StopAsync"/> cancels and waits on.
    /// </summary>
    /// <param name="ct">
    /// The run's own linked token. Cancelling it ends the startup steps as well as the loop, which is
    /// the point: before #506 the startup ran on the caller's token only and no stop could reach it.
    /// </param>
    /// <param name="readiness">Completion for this run's startup attempt.</param>
    private async Task RunCoreAsync(CancellationToken ct, TaskCompletionSource readiness)
    {
        // Rehydrate persisted conversation history before the loop processes any input. The agent
        // pool creates a loop and starts it via RunAsync without ever calling RecoverAsync, so
        // without this an agent recreated after a restart (or a mode/provider switch, which also
        // rebuilds the agent) begins with empty history and the LLM loses all prior context even
        // though every message is still in the store. Idempotent via _historyRecovered, so callers
        // that already recovered explicitly are not double-restored.
        if (Store != null && !_historyRecovered)
        {
            // History recovery is best-effort enrichment: a transient store/IO/deserialization
            // fault must degrade to empty history, not crash agent startup. Genuine
            // caller-cancellation still propagates.
            try
            {
                _ = await RecoverAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _historyRecovered = false; // let a later explicit RecoverAsync retry
                Logger.LogWarning(
                    ex,
                    "History recovery failed for thread {ThreadId}; starting with empty history",
                    ThreadId
                );
            }
        }

        await OnRunStartingAsync(ct);

        if (RunLedgerStore != null && !_runLedgerReconciled)
        {
            _runLedgerReconciled = true;
            await ReconcileRunLedgerAsync(ct);
        }

        // The same restart argument, one guard of its own: lifecycle persistence is configured
        // independently of the run ledger, so a host can have dangling lifecycle runs to close
        // without having a ledger at all.
        if (!_lifecycleReconciled)
        {
            _lifecycleReconciled = true;
            await Lifecycle.ReconcileInterruptedRunsAsync(ct);
        }

        // Rebuild conversation usage accounting from durable per-attempt records before processing input,
        // so an agent recreated after a restart continues the running total (and dedups already-counted
        // attempts) instead of overwriting the persisted aggregate with only post-restart usage (#196).
        if (UsageLedger != null && Store != null && !_usageHydrated)
        {
            _usageHydrated = true;
            try
            {
                var snapshot = await ConversationUsageProjection.LoadSnapshotAsync(Store, ThreadId, ct);
                if (snapshot is not null)
                {
                    UsageLedger.SeedFromRecords(snapshot.Records, snapshot.FoldedRevision);
                    lock (_usageWriterLock)
                    {
                        _lastDurableUsageRevision = Math.Max(_lastDurableUsageRevision, snapshot.FoldedRevision);
                        _aggregateOnlyUsage = snapshot.Aggregate;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Usage rebuild failed for thread {ThreadId}; starting usage empty", ThreadId);
            }
        }

        await OnBeforeRunAsync();

        Logger.LogInformation("{AgentType} started. ThreadId: {ThreadId}", GetType().Name, ThreadId);

        // The completeness stamping and the terminal flush wrap the LOOP only, exactly as they did
        // when this method was the tail of RunAsync: a startup step that throws has produced no
        // provider usage to stamp or flush, and giving it a terminal outcome would invent one.
        try
        {
            var loopTask = RunLoopAsync(ct);
            if (loopTask.IsCompleted)
            {
                await loopTask;
                _ = readiness.TrySetException(
                    new InvalidOperationException("Agent loop exited before startup completed.")
                );
                _ = readiness.Task.Exception;
            }
            else
            {
                _ = readiness.TrySetResult();
                await loopTask;
            }

            // Clean terminal exit (loop returned, incl. a deliberate cancellation): every provider call
            // this loop observed is captured, so the conversation's usage is Complete (#196, BUG 2).
            SetUsageCompleteness(UsageCompleteness.Complete, force: true);
        }
        catch (OperationCanceledException)
        {
            // A deliberate stop/dispose surfaced as cancellation — captured usage is durable; still Complete.
            SetUsageCompleteness(UsageCompleteness.Complete, force: true);
            throw;
        }
        catch
        {
            // The run faulted: usage up to the fault is captured, but some incurred usage may be missing.
            SetUsageCompleteness(UsageCompleteness.Partial, force: true);
            throw;
        }
        finally
        {
            // Guarantee the conversation's final usage snapshot (and its terminal completeness) is durable
            // before the run returns — a completed/cancelled run must not leave the latest aggregate only in
            // memory (#196).
            await FlushUsageAsync();
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(TimeSpan? timeout = null)
    {
        if (_internalCts == null || _runTask == null)
        {
            return;
        }

        Logger.LogInformation("Stopping {AgentType}...", GetType().Name);

        // Signal cancellation
        await _internalCts.CancelAsync();

        // NOTE: We intentionally do NOT complete the input channel here
        // to allow restart via RunAsync. The channel will be recreated if needed.
        // The cancellation token signals the loop to exit cleanly.

        // Wait for loop to finish
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(30);
        try
        {
            await _runTask.WaitAsync(effectiveTimeout);
        }
        catch (TimeoutException)
        {
            // The loop did NOT stop, so this method must not go on to behave as though it had (#506).
            // Clearing _runTask/_internalCts below published a stopped-looking agent - IsRunning
            // false, and a fresh RunAsync accepted - on top of a run that was still going, so the
            // caller's next move (dispose, or restart) raced live work it had been told was over.
            // Leaving them in place keeps IsRunning truthful and keeps disposal's own StopAsync
            // waiting on the real task rather than on nothing.
            //
            // Terminalizing outstanding lifecycle runs is skipped for the same reason: the loop may
            // still complete them itself. DisposeCoreAsync terminalizes as Interrupted afterwards,
            // which is the accurate outcome for a run that never stopped.
            Logger.LogError(
                "Loop stop timed out after {Timeout} for thread {ThreadId}; the run is STILL RUNNING and "
                    + "this agent continues to report it as such",
                effectiveTimeout,
                ThreadId
            );
            return;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // Clean up for potential restart
        _runTask = null;
        _internalCts?.Dispose();
        _internalCts = null;

        // A run cancelled mid-flight never reaches CompleteRunAsync — the loops deliberately let
        // OperationCanceledException escape their per-run handler — so its completion has to come
        // from here or a subscriber holds an unpaired start forever. CancellationToken.None: the
        // token that ended the run must not also cancel the event that says so.
        await Lifecycle.TerminalizeOutstandingAsync(LifecycleRunOutcomes.Cancelled, CancellationToken.None);

        Logger.LogInformation("{AgentType} stopped, ready for restart", GetType().Name);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        var owned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task inFlight;
        lock (_replayLock)
        {
            // Marking disposed under the lock that gates subscriber admission closes the window where
            // a subscriber registers behind the teardown drain below. Publishing the teardown task
            // under the same lock makes disposal idempotent AND awaitable: a plain bool guard lets a
            // second caller return "disposed" while the first teardown is still running, handing back
            // a half-disposed agent.
            _isDisposed = true;
            inFlight = _disposeTask ??= owned.Task;
        }

        if (!ReferenceEquals(inFlight, owned.Task))
        {
            return new ValueTask(inFlight);
        }

        // The FIRST caller awaits the very task every later caller awaits, rather than the teardown's
        // own. Returning the latter would give a failing teardown TWO faulted tasks — the one this
        // caller handles, and the published one that only a second caller would ever look at. With a
        // single caller (one `await using`, the common case) nobody observes the published fault, so
        // the task finaliser re-raises it on TaskScheduler.UnobservedTaskException long after the
        // disposal it belongs to was handled correctly. DisposeOnceAsync therefore PUBLISHES its
        // outcome instead of throwing, which leaves its own task always successful and safe to drop.
        _ = DisposeOnceAsync(owned);
        return new ValueTask(owned.Task);
    }

    /// <summary>
    /// Runs the one-and-only teardown and publishes its outcome — success or fault — to the single
    /// task every caller of <see cref="DisposeAsync"/> awaits.
    /// </summary>
    /// <param name="completion">The published completion this teardown's outcome is reported on.</param>
    private async Task DisposeOnceAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync();
        }
        catch (Exception ex)
        {
            _ = completion.TrySetException(ex);
            return;
        }

        _ = completion.TrySetResult();
    }

    private async Task DisposeCoreAsync()
    {
        // Channel teardown is what ENDS every live stream, so it cannot be conditional on ANY
        // earlier step succeeding. Guarding only OnDisposeAsync left every step before it — a run
        // loop that faulted and resurfaces through StopAsync, a lifecycle terminalization, a
        // CancellationTokenSource already disposed by a racing caller — able to abandon the
        // teardown outright, leaving every SubscribeAsync/ExecuteRunAsync enumerator parked forever
        // on a channel nobody will ever complete: the agent is gone AND its readers never learn.
        // The finally is therefore OUTERMOST, wrapping the whole body rather than one step of it.
        //
        // It reports no exception of its own — CompleteChannelsOnDisposeAsync RETURNS its failure
        // instead of throwing — because a finally that throws REPLACES the in-flight exception, and
        // a subscriber hook failing during cleanup must never be what the caller sees in place of
        // the real reason disposal failed.
        Exception? cleanupFailure;
        try
        {
            // Before StopAsync, so an internal enqueue still parked on a full channel is released
            // rather than holding the loop's shutdown open behind it.
            await _lifetimeCts.CancelAsync();

            await StopAsync();

            // Disposal is a terminal boundary: if no run-level outcome stamped completeness (e.g. the loop was
            // disposed without RunAsync having reached its finally, or only descendant usage was relayed), mark
            // Complete — but never upgrade a run's Partial. force: false only advances from InProgress (#196).
            SetUsageCompleteness(UsageCompleteness.Complete, force: false);

            // Normally a no-op: StopAsync has already closed whatever was in flight. It matters for an
            // agent disposed without ever having been started-and-stopped, whose lifecycle runs would
            // otherwise never be closed by anyone.
            await Lifecycle.TerminalizeOutstandingAsync(LifecycleRunOutcomes.Interrupted, CancellationToken.None);

            // Final durability boundary: flush any usage write scheduled by a late/background descendant that
            // finished after the run stopped, so it is persisted rather than lost at shutdown (#196).
            await FlushUsageAsync();

            _internalCts?.Dispose();
            _lifetimeCts.Dispose();

            await OnDisposeAsync();
        }
        finally
        {
            cleanupFailure = await CompleteChannelsOnDisposeAsync();

            await FlushPendingSavesAsync();

            // Inside the finally so a failed disposal still suppresses finalization: the object is
            // just as disposed either way, and only the reporting differs.
            GC.SuppressFinalize(this);
        }

        // Reached only when the body completed, so there is no earlier failure to preserve and a
        // returned cleanup failure would otherwise be swallowed into a silent success.
        if (cleanupFailure != null)
        {
            ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
    }

    /// <summary>
    /// Ends the input channel and every subscriber's stream, then runs each subscriber's completion
    /// hook. Never throws - it RETURNS the failure instead - so that it is safe to call from the
    /// outermost <see langword="finally"/> of <see cref="DisposeCoreAsync"/> without replacing the
    /// failure that sent us there.
    /// </summary>
    /// <returns>
    /// The hook failure worth reporting, or <see langword="null"/> when every hook succeeded. The
    /// caller decides whether to surface it, because an earlier failure outranks it.
    /// </returns>
    private async Task<Exception?> CompleteChannelsOnDisposeAsync()
    {
        // Complete input channel on disposal (final cleanup - no restart possible)
        _ = _inputChannel.Writer.TryComplete();

        // Close all subscriber channels. Disposal is not a slow-consumer eviction, so it never
        // touches RecoveryControl - a subscriber still reading here simply sees its channel end
        // (no StreamRecoveryMessage), same as any other clean shutdown. Drain the map under
        // _replayLock and remove BEFORE completing (matching PublishToSubscriber's slow-consumer
        // path and SubscribeAsync's own unsubscribe cleanup): once a subscriber is removed here, a
        // concurrent publish's snapshot can no longer also see it, so it can never race this
        // teardown into wrongly setting RecoveryControl on an ordinary disposal. Draining under the
        // lock (which _isDisposed was set beneath) is what makes the drain final — no admission can
        // follow it.
        KeyValuePair<string, Subscriber>[] subscribers;
        lock (_replayLock)
        {
#pragma warning disable IDE0305 // See PublishToAllAsync: ToArray() is the only torn-snapshot-free copy.
            subscribers = _outputSubscribers.ToArray();
#pragma warning restore IDE0305
            _outputSubscribers.Clear();
        }

        // PHASE 1 - end every stream first, in a pass that cannot fail. Completing a writer and
        // running its hook per subscriber in ONE pass made each subscriber's hook a gate on the
        // NEXT subscriber's stream ever ending: a single throwing hook and every client after it in
        // the snapshot hangs forever on a channel that is now unreachable. The ordering is the fix;
        // the error handling below only decides what gets reported.
        foreach (var (_, subscriber) in subscribers)
        {
            _ = subscriber.Channel.Writer.TryComplete();
        }

        // PHASE 2 - notify, each hook independently, so one failure cannot skip the others.
        List<Exception>? failures = null;
        foreach (var (subscriberId, _) in subscribers)
        {
            try
            {
                await OnSubscriberChannelCompletedDuringDisposeAsync(subscriberId);
            }
            catch (Exception ex)
            {
                Logger.LogError(
                    ex,
                    "Subscriber {SubscriberId} teardown hook failed during disposal of thread {ThreadId}",
                    subscriberId,
                    ThreadId
                );
                (failures ??= []).Add(ex);
            }
        }

        return failures switch
        {
            null => null,
            // A lone failure reports AS ITSELF: the overwhelmingly common case hands the caller the
            // real exception to catch rather than an AggregateException it has to unwrap first.
            [var only] => only,
            _ => new AggregateException("One or more subscriber teardown hooks failed during disposal.", failures),
        };
    }

    #endregion

    #region Run Lifecycle Helpers

    /// <summary>
    /// Resolves the explicit fork parent for a batch of inputs.
    /// Returns the first non-null/non-empty <see cref="UserInput.ParentRunId"/> in the batch and
    /// whether the resolution came from caller input (an explicit fork) vs. no fork at all.
    /// Empty strings are treated as null per the contract on <see cref="UserInput.ParentRunId"/>.
    /// </summary>
    /// <remarks>
    /// When a batch contains more than one distinct non-null <c>ParentRunId</c> (an extremely
    /// rare cross-caller race), the first-encountered value wins and the divergent set is logged
    /// at warning level. Mixed batches still mark <c>IsExplicitFork = true</c> so the
    /// signal is not silently dropped.
    /// </remarks>
    /// <param name="inputs">The queued inputs from the batch.</param>
    /// <returns>
    /// A tuple of (parent run id from caller input or null, whether caller explicitly forked).
    /// </returns>
    protected (string? ParentRunId, bool IsExplicitFork) ResolveBatchParent(IReadOnlyList<QueuedInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        string? first = null;
        HashSet<string>? distinct = null;

        foreach (var q in inputs)
        {
            var p = q.Input.ParentRunId;
            if (string.IsNullOrEmpty(p))
            {
                continue;
            }

            if (first == null)
            {
                first = p;
                continue;
            }

            if (!string.Equals(p, first, StringComparison.Ordinal))
            {
                distinct ??= new HashSet<string>(StringComparer.Ordinal) { first };
                _ = distinct.Add(p);
            }
        }

        if (distinct != null && distinct.Count > 1)
        {
            Logger.LogWarning(
                "Mixed ParentRunId values in batch ({Count} distinct: {Parents}); using first-encountered '{First}'.",
                distinct.Count,
                string.Join(",", distinct),
                first
            );
        }

        return (first, first != null);
    }

    /// <summary>
    /// Start a new run for the given inputs. Call this from RunLoopAsync when ready to process.
    /// When run-ledger persistence is enabled, mints the run id and durably records it as
    /// <see cref="RunStatus.Queued"/> in a single step (so a runId is never handed back without
    /// a corresponding ledger row), then immediately transitions the row to
    /// <see cref="RunStatus.InProgress"/> since turn execution begins synchronously after this
    /// returns. These are two separate durable writes — restart reconciliation can therefore
    /// observe either a dangling Queued row (crash between the two writes) or a dangling
    /// InProgress row (crash after, before the terminal write in <see cref="CompleteRunAsync"/>).
    /// </summary>
    /// <param name="inputs">The queued inputs to process in this run</param>
    /// <param name="parentRunId">Optional parent run ID (defaults to latest run)</param>
    /// <param name="ct">Cancellation token</param>
    /// <param name="wasForked">
    /// Whether the caller asked this run to inherit provider-side context from
    /// <paramref name="parentRunId"/>. Reported on the lifecycle <c>run_started</c> event, where it
    /// describes context inheritance only — a run can carry a parent without being a fork.
    /// </param>
    /// <param name="runId">
    /// The id to start the run under, when the caller already committed to one. A delayed tool
    /// result has to name the run its resolution will cause <em>before</em> that run exists, so that
    /// the durable resolution record and the run itself cannot disagree; every other caller leaves
    /// this null and gets a freshly minted id.
    /// </param>
    /// <param name="causeKind">Why the run started. See <c>LifecycleRunCauseKinds</c>.</param>
    /// <param name="causeToolCallId">
    /// The tool call whose result caused the run, for a delayed-result child.
    /// </param>
    /// <returns>The run assignment</returns>
    protected async Task<RunAssignment> StartRunAsync(
        IReadOnlyList<QueuedInput> inputs,
        string? parentRunId = null,
        CancellationToken ct = default,
        bool wasForked = false,
        string? runId = null,
        string? causeKind = null,
        string? causeToolCallId = null
    )
    {
        ArgumentNullException.ThrowIfNull(inputs);

        runId ??= Guid.NewGuid().ToString("N");
        var generationId = Guid.NewGuid().ToString("N");
        var inputIds = inputs.Select(i => i.ReceiptId).ToList();

        lock (_stateLock)
        {
            parentRunId ??= _latestRunId;
            _currentRunId = runId;
        }

        if (RunLedgerStore != null)
        {
            var createdAt = DateTimeOffset.UtcNow;
            await RunLedgerStore.UpsertRunLedgerAsync(
                new RunLedgerEntry(ThreadId, runId, RunStatus.Queued, inputIds, createdAt, createdAt),
                ct
            );
            await RunLedgerStore.UpsertRunLedgerAsync(
                new RunLedgerEntry(ThreadId, runId, RunStatus.InProgress, inputIds, createdAt, DateTimeOffset.UtcNow),
                ct
            );

            // Now folded into the run's own InputIds above — the pre-run acceptance record has
            // served its purpose (see TrySendAsync) and would otherwise accumulate forever.
            foreach (var inputId in inputIds)
            {
                await RunLedgerStore.RemoveAcceptedInputAsync(ThreadId, inputId, ct);
            }
        }

        await Lifecycle.RunStartedAsync(
            runId,
            generationId,
            parentRunId,
            causeKind: causeKind,
            causeToolCallId: causeToolCallId,
            wasForked: wasForked,
            ct: ct
        );

        Logger.LogInformation(
            "Starting run {RunId} (parent: {ParentRunId}, generation: {GenerationId}, inputs: {InputCount})",
            runId,
            parentRunId ?? "none",
            generationId,
            inputs.Count
        );

        return new RunAssignment(runId, generationId, inputIds, parentRunId);
    }

    /// <summary>
    /// Marks the start of a model turn for lifecycle reporting. Emits nothing on its own.
    /// </summary>
    /// <param name="runId">The run the turn belongs to.</param>
    /// <param name="generationId">The generation id the turn runs under.</param>
    /// <remarks>
    /// Pair every call with <see cref="CompleteTurnAsync"/> on the path where the turn finishes
    /// normally. Abnormal endings need no call: a turn still open when the run terminalizes is
    /// reported by the finalizer with the run's own outcome, which is what keeps error,
    /// cancellation, and teardown from needing a copy of this logic in each loop.
    /// </remarks>
    protected void BeginTurn(string runId, string generationId) => Lifecycle.TurnStarted(runId, generationId);

    /// <summary>
    /// Folds a message the current turn produced into that turn's lifecycle report.
    /// </summary>
    /// <param name="runId">The run the turn belongs to.</param>
    /// <param name="generationId">The generation id the turn runs under.</param>
    /// <param name="message">The message the turn produced.</param>
    /// <remarks>
    /// Call this for every message a turn emits, streaming fragments included — the seam decides
    /// what counts, so <c>message_count</c> means the same thing whichever loop reported it.
    /// </remarks>
    protected void ObserveTurnMessage(string runId, string generationId, IMessage message) =>
        Lifecycle.ObserveTurnMessage(runId, generationId, message);

    /// <summary>
    /// Reports a turn that reached its final state.
    /// </summary>
    /// <param name="runId">The run the turn belongs to.</param>
    /// <param name="generationId">The generation id the turn ran under.</param>
    /// <param name="outcome">How it ended. Defaults to <see cref="LifecycleTurnOutcomes.Completed"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// This is the one turn-finalization seam every loop shares. What a "turn" is differs by
    /// provider — the raw loop takes one per model round-trip, while a CLI-backed loop runs its own
    /// agentic loop behind a single generation id and so reports one turn per run — but the event a
    /// subscriber receives is the same shape and the same guarantee either way: one final report per
    /// generation the loop accepted, never a streaming fragment.
    /// </remarks>
    protected Task CompleteTurnAsync(
        string runId,
        string generationId,
        string? outcome = null,
        CancellationToken ct = default
    ) => Lifecycle.TurnCompletedAsync(runId, generationId, outcome ?? LifecycleTurnOutcomes.Completed, ct: ct);

    /// <summary>
    /// Reports the discovered context a provider request is about to carry, reading it back out of
    /// the request itself.
    /// </summary>
    /// <param name="runId">The run whose request carries the context.</param>
    /// <param name="generationId">The turn whose request carries it.</param>
    /// <param name="request">The request as it will be dispatched.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <para>
    /// Call this from the dispatch site, on the snapshot that is being sent and after nothing else
    /// will touch it. Reporting from anywhere earlier would describe context that was merely
    /// intended — the discovery that got cancelled, superseded, or dropped between rendering and
    /// sending would be announced as delivered.
    /// </para>
    /// <para>
    /// The scan is skipped entirely when nobody subscribes, so a loop without lifecycle pays nothing
    /// for it.
    /// </para>
    /// </remarks>
    protected Task ReportContextLoadedAsync(
        string runId,
        string generationId,
        IEnumerable<IMessage>? request,
        CancellationToken ct = default
    ) =>
        Lifecycle.PublishesEvents
            ? Lifecycle.ContextLoadedAsync(runId, generationId, RenderedContextBlock.ScanRequest(request), ct)
            : Task.CompletedTask;

    /// <summary>
    /// Reports the discovered context a rendered prompt is about to carry, for providers whose
    /// request is a single string rather than a message list.
    /// </summary>
    /// <param name="runId">The run whose prompt carries the context.</param>
    /// <param name="generationId">The turn whose prompt carries it.</param>
    /// <param name="prompt">The prompt as it will be dispatched.</param>
    /// <param name="phase">
    /// How context in this prompt entered the conversation. Defaults to
    /// <see cref="LifecycleContextPhases.MidSession"/>, which is what a per-turn prompt carries — a
    /// CLI provider takes its boot instructions through a separate session-start call, not through
    /// the turn prompt.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    protected Task ReportContextLoadedAsync(
        string runId,
        string generationId,
        string? prompt,
        string? phase = null,
        CancellationToken ct = default
    ) =>
        Lifecycle.PublishesEvents
            ? Lifecycle.ContextLoadedAsync(
                runId,
                generationId,
                RenderedContextBlock.Scan(prompt, phase ?? LifecycleContextPhases.MidSession),
                ct
            )
            : Task.CompletedTask;

    /// <summary>
    /// Durably folds newly-injected input receipt ids into the active run's ledger entry.
    /// Called by <c>MultiTurnAgentLoop</c> at its injection point — where a new send that
    /// arrives while a run is still in-flight is folded into that same run
    /// (<see cref="RunAssignment.WasInjected"/>) rather than starting a new one — so the ledger's
    /// <see cref="RunLedgerEntry.InputIds"/> stays the source of truth an injected inputId
    /// resolves through to its shared run. No-op when run-ledger persistence is disabled.
    /// </summary>
    /// <param name="runId">The active run the inputs were injected into.</param>
    /// <param name="injectedInputIds">The newly-injected inputs' receipt ids.</param>
    /// <param name="ct">Cancellation token</param>
    protected async Task RecordInjectedInputsAsync(
        string runId,
        IReadOnlyList<string> injectedInputIds,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(injectedInputIds);

        if (RunLedgerStore == null || injectedInputIds.Count == 0)
        {
            return;
        }

        var existing = await RunLedgerStore.LoadRunLedgerAsync(runId, ct);
        if (existing == null)
        {
            Logger.LogWarning(
                "No run ledger entry found for RunId {RunId} to record injected inputs {InputIds}",
                runId,
                string.Join(",", injectedInputIds)
            );
            return;
        }

        var mergedInputIds = existing.InputIds.Union(injectedInputIds, StringComparer.Ordinal).ToList();
        await RunLedgerStore.UpsertRunLedgerAsync(
            existing with
            {
                InputIds = mergedInputIds,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            ct
        );

        // Same cleanup as StartRunAsync: these ids are now covered by the run's InputIds.
        foreach (var injectedInputId in injectedInputIds)
        {
            await RunLedgerStore.RemoveAcceptedInputAsync(ThreadId, injectedInputId, ct);
        }
    }

    /// <summary>
    /// Complete a run: persists the terminal run-ledger status, then publishes the completion
    /// message. The ledger write happens FIRST and is allowed to throw and propagate — the REST
    /// status API treats the ledger as the source of truth, so a subscriber must never observe a
    /// <see cref="RunCompletedMessage"/> for a run whose terminal status failed to persist (which
    /// would otherwise let <c>GET /status</c> keep reporting <see cref="RunStatus.InProgress"/>
    /// after completion was broadcast). Propagating also means a persistence failure here is
    /// caught by the caller's per-run try/catch as a run failure, so at most one terminal outcome
    /// is ever published for a given run — not a Completed publish followed by a later Errored one.
    /// Before any of that, it waits for the usage writes already scheduled for this run, so a consumer
    /// that sees the run complete also sees its usage saved (#855). A failed usage write is logged and
    /// does not fail the run.
    /// </summary>
    /// <param name="runId">The run ID that completed</param>
    /// <param name="generationId">The generation ID</param>
    /// <param name="wasForked">Whether the run was forked due to new input</param>
    /// <param name="forkedToRunId">The run ID that was forked to (if applicable)</param>
    /// <param name="pendingMessageCount">Number of pending message batches waiting to be processed</param>
    /// <param name="isError">Whether the run completed due to an error</param>
    /// <param name="errorMessage">Error message when isError is true</param>
    /// <param name="errorCode">
    /// Machine-readable reason when isError is true and the failure has one, carried on both the lifecycle error
    /// and <see cref="RunCompletedMessage.ErrorCode"/>. Null leaves the failure unclassified.
    /// </param>
    /// <param name="outcome">
    /// The lifecycle outcome to report, overriding the completed/error default. Used by a
    /// delayed-result child that deliberately took no turn, which is a success the plain
    /// <c>completed</c> outcome would misdescribe. The <em>ledger</em> status is unaffected — such a
    /// run really did complete, so a caller polling status must not be told otherwise.
    /// </param>
    /// <param name="ct">Cancellation token</param>
    protected async Task CompleteRunAsync(
        string runId,
        string generationId,
        bool wasForked = false,
        string? forkedToRunId = null,
        int pendingMessageCount = 0,
        bool isError = false,
        string? errorMessage = null,
        string? errorCode = null,
        string? outcome = null,
        CancellationToken ct = default
    )
    {
        // Persist this run's observed usage before any terminal ledger/lifecycle/completion becomes
        // visible. Capture only already-scheduled observations; the reusable conversation and later
        // descendants remain live, so this boundary must not force terminal completeness or join them.
        await FlushUsageAsync(forceWrite: false, ct: ct);

        // Same for the run's transcript rows, which AddToHistory saves without waiting: a reader that acts on
        // the completion (a sub-agent roster saying the child finished, then a replay of its transcript) should
        // find them in the store. This is best effort. Only saves already issued are waited for, and only for a
        // bounded time: a store that never answers must not hold the run's end, whose callers may pass no token
        // at all. Past the budget the rows are still on their way, in order, when the completion goes out.
        WaitingForIssuedSavesForTest?.Invoke();
        _ = await WaitForIssuedSavesWithinBudgetAsync(runId, ct);
        // A stop that landed at any point of that wait, even while it was logging, still stops the run: the
        // terminal writes and the publish below do not observe the token themselves.
        ct.ThrowIfCancellationRequested();

        if (RunLedgerStore != null)
        {
            var existing = await RunLedgerStore.LoadRunLedgerAsync(runId, ct);
            if (existing != null)
            {
                var status = isError ? RunStatus.Errored : RunStatus.Completed;
                await RunLedgerStore.UpsertRunLedgerAsync(
                    existing with
                    {
                        Status = status,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                    ct
                );
            }
            else
            {
                Logger.LogWarning(
                    "No run ledger entry found for RunId {RunId} at completion; skipping terminal ledger write",
                    runId
                );
            }
        }

        // Terminalize before broadcasting, for the same reason the ledger write comes first: the
        // durable CAS is what decides whether this caller is the one that ends the run, and a
        // subscriber must not see a completion that lost that race.
        _ = await Lifecycle.TryCompleteRunAsync(
            runId,
            generationId,
            outcome ?? (isError ? LifecycleRunOutcomes.Error : LifecycleRunOutcomes.Completed),
            isError
                ? new LifecycleError { Code = errorCode ?? string.Empty, Message = errorMessage ?? "The run failed." }
                : null,
            ct: ct
        );

        // The run ends here, before anyone is told it ended: a subscriber that acts on the completion (a
        // mode switch, a reconfigure) must not find this run still in progress and be refused as busy.
        lock (_stateLock)
        {
            _latestRunId = runId;
            _currentRunId = null;
        }

        var completion = new RunCompletedMessage
        {
            CompletedRunId = runId,
            WasForked = wasForked,
            ForkedToRunId = forkedToRunId,
            ThreadId = ThreadId,
            GenerationId = generationId,
            HasPendingMessages = pendingMessageCount > 0,
            PendingMessageCount = pendingMessageCount,
            IsError = isError,
            ErrorMessage = errorMessage,
            ErrorCode = isError ? errorCode : null,
        };
        if (PublishingRunCompletionForTest is { } publishing)
        {
            await publishing(completion);
        }

        await PublishToAllAsync(completion, ct);

        if (isError)
        {
            Logger.LogWarning("Run {RunId} completed with error: {ErrorMessage}", runId, errorMessage);
        }
        else
        {
            Logger.LogInformation("Run {RunId} completed. WasForked: {WasForked}", runId, wasForked);
        }

        // Persist metadata after run completes
        await UpdateMetadataAsync(ct);
    }

    /// <summary>
    /// Reconciles run-ledger state left behind by a prior process instance. Runs once per
    /// process start (guarded by <c>_runLedgerReconciled</c> in <see cref="RunAsync"/>), never on
    /// an explicit in-process restart. Two kinds of dangling state are resolved, both to
    /// <see cref="RunStatus.Interrupted"/>:
    /// - A <see cref="RunStatus.Queued"/> or <see cref="RunStatus.InProgress"/> ledger row: this
    ///   process just started, so nothing can still be running it.
    /// - An accepted-input record (<see cref="IRunLedgerStore.ListAcceptedInputIdsAsync"/>) whose
    ///   inputId is not covered by any ledger entry's <see cref="RunLedgerEntry.InputIds"/>: the
    ///   input was durably accepted (see <see cref="TrySendAsync(UserInput, CancellationToken)"/>) but the
    ///   process crashed
    ///   before a run was ever assigned to it. A synthetic orphan ledger row is created so
    ///   resolving by that inputId needs no restart-specific branch of its own. An input THIS
    ///   instance accepted is excluded: it is queued here, not left behind by a crash.
    /// Reconciliation failures are logged and swallowed — a transient store fault here must not
    /// prevent the agent from starting.
    /// </summary>
    private async Task ReconcileRunLedgerAsync(CancellationToken ct)
    {
        if (RunLedgerStore == null)
        {
            return;
        }

        try
        {
            var runs = await RunLedgerStore.ListRunLedgerAsync(ThreadId, ct);
            var coveredInputIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var run in runs)
            {
                foreach (var id in run.InputIds)
                {
                    _ = coveredInputIds.Add(id);
                }

                if (run.Status is RunStatus.Queued or RunStatus.InProgress)
                {
                    await RunLedgerStore.UpsertRunLedgerAsync(
                        run with
                        {
                            Status = RunStatus.Interrupted,
                            UpdatedAt = DateTimeOffset.UtcNow,
                        },
                        ct
                    );
                    Logger.LogWarning(
                        "Marking dangling run {RunId} (status {Status}) Interrupted on restart for thread {ThreadId}",
                        run.RunId,
                        run.Status,
                        ThreadId
                    );
                }
            }

            var acceptedInputIds = await RunLedgerStore.ListAcceptedInputIdsAsync(ThreadId, ct);

            // Snapshot taken AFTER the read: every id the read could see was noted before its write.
            HashSet<string> ownAccepts;
            lock (_ownAcceptsLock)
            {
                ownAccepts = new HashSet<string>(_acceptedBeforeReconcile ?? [], StringComparer.Ordinal);
            }

            foreach (var inputId in acceptedInputIds)
            {
                if (coveredInputIds.Contains(inputId) || ownAccepts.Contains(inputId))
                {
                    continue;
                }

                var orphanRunId = Guid.NewGuid().ToString("N");
                var now = DateTimeOffset.UtcNow;
                await RunLedgerStore.UpsertRunLedgerAsync(
                    new RunLedgerEntry(ThreadId, orphanRunId, RunStatus.Interrupted, [inputId], now, now),
                    ct
                );
                Logger.LogWarning(
                    "Synthesized orphan Interrupted run {RunId} for accepted-but-never-assigned InputId {InputId} on restart for thread {ThreadId}",
                    orphanRunId,
                    inputId,
                    ThreadId
                );
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                ex,
                "Run-ledger reconciliation failed for thread {ThreadId}; continuing without it",
                ThreadId
            );
        }
        finally
        {
            // Never runs again for this instance, so later accepts need no tracking.
            lock (_ownAcceptsLock)
            {
                _acceptedBeforeReconcile = null;
            }
        }
    }

    #endregion

    #region Abstract/Virtual Members

    /// <summary>
    /// Called before the run loop starts. Override to perform async initialization.
    /// </summary>
    protected virtual Task OnBeforeRunAsync()
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Called during disposal. Override to clean up implementation-specific resources asynchronously.
    /// </summary>
    protected virtual Task OnDisposeAsync()
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Test seam only (no-op in production): invoked once per subscriber during
    /// <see cref="DisposeAsync"/>'s teardown, after EVERY subscriber's output channel has been
    /// completed (see <see cref="CompleteChannelsOnDisposeAsync"/>'s two phases - a throwing hook
    /// must not be able to strand a later subscriber's stream). Lets a test deterministically
    /// simulate <see cref="PublishToSubscriber"/> racing this instant - no sleeps, no real thread
    /// timing - to prove ordinary disposal can never set <see cref="Subscriber.RecoveryControl"/>
    /// the way a slow-consumer eviction does.
    /// </summary>
    internal virtual ValueTask OnSubscriberChannelCompletedDuringDisposeAsync(string subscriberId) =>
        ValueTask.CompletedTask;

    /// <summary>
    /// Called after the run loop stops. Override to perform async cleanup after each run cycle.
    /// </summary>
    protected virtual Task OnAfterRunAsync()
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// The main run loop. Implementation owns this entirely and decides:
    /// - When to drain inputs from the queue (TryDrainInputs or InputReader.WaitToReadAsync)
    /// - When to start runs (StartRunAsync)
    /// - How to handle mid-run input (poll between turns vs concurrent watching)
    /// - When to complete runs (CompleteRunAsync)
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    protected abstract Task RunLoopAsync(CancellationToken ct);

    #endregion
}
