using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using AchieveAi.LmDotnetTools.LmAgentInfra.Auth;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmLifecycle;
using AchieveAi.LmDotnetTools.LmLifecycle.Payloads;
using AchieveAi.LmDotnetTools.LmLifecycle.Serialization;
using AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;
using AchieveAi.LmDotnetTools.Sandbox;

namespace AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;

/// <summary>
/// Per-session binding the context-discovery webhook needs to convert a discovered subagent into
/// a live template: the catalog the loop reads (<see cref="Source"/>) plus the agent factory the
/// template's spawn-time wiring will reuse (<see cref="AgentFactory"/> and
/// <see cref="CharacteristicsAgentFactory"/>). The factories are provider-specific and only known
/// at agent-creation time, so they must travel with the source rather than be re-derived inside the
/// webhook handler.
/// </summary>
public sealed record SubAgentSessionBinding(MutableSubAgentTemplateSource Source, Func<IStreamingAgent> AgentFactory)
{
    /// <summary>
    /// Optional factory that creates the provider agent from resolved spawn characteristics.
    /// </summary>
    public Func<SubAgentCharacteristics, SubAgentProviderAgent>? CharacteristicsAgentFactory { get; init; }
}

/// <summary>
/// A sandbox session created against the gateway and bound to a workspace directory.
/// </summary>
/// <param name="WorkspaceId">Logical workspace key the session was created for (v1 always
/// <c>"default"</c>).</param>
/// <param name="SessionId">Gateway session id; sent as the <c>X-Session-ID</c> header on tool
/// calls.</param>
/// <param name="WorkspaceRelPath">Workspace path relative to the gateway's workspace base, as
/// requested at creation time.</param>
/// <param name="HostPath">Despite the name, the workspace path INSIDE the sandbox container as the gateway
/// reported it (<see cref="SandboxInfo.WorkspaceContainerPath"/>, e.g. <c>/workspace</c>, long-path <c>\\?\</c>
/// prefix stripped), never a local host path: the path the model uses for absolute-path file tools. Read files
/// under it through the gateway, not the local file system.</param>
/// <param name="PluginResolution">How the gateway resolved this session's plugin selection, exactly
/// as it reported at creation. <see langword="null"/> when the gateway reported no resolution block
/// at all — a strictly weaker claim than a resolution saying filtering is unsupported, and the two
/// must never be conflated by the capability gate above this layer.</param>
/// <param name="Marketplaces">The marketplace aliases this session was actually created with, AFTER
/// the global-config fallback was applied — not the raw request. Recorded so a later recreate of the
/// same session (today: a plugin-selection migration) can reproduce its marketplace scope instead of
/// re-deriving it from whatever the global default happens to be by then. <see langword="null"/> when
/// the create omitted the field and let the gateway pick its own default.</param>
/// <param name="Image">The image ref the gateway acknowledged on create (its default when the workspace
/// named none); <see langword="null"/> from a gateway that predates client images.</param>
/// <param name="ImageDigest">The resolved image digest, when the gateway could resolve one.</param>
/// <param name="ImageReport">The gateway's conformance report for the image, including its warnings.</param>
/// <param name="WorkspaceWorkingDir">The workspace-relative working directory the gateway acknowledged (the
/// only place agents can write; ADR 0044), or <see langword="null"/> when none is set.</param>
/// <param name="ReadOnlyEgress">True when this session was created with read-only ADO and GitHub egress (see
/// <see cref="WorkspaceRef.ReadOnlyEgress"/>): set from the same value that built its network rules.</param>
/// <param name="OwnerThreadId">The one conversation this sandbox belongs to (see <see cref="WorkspaceRef.OwnerThreadId"/>),
/// or <see langword="null"/> for the workspace's shared sandbox.</param>
public sealed record SandboxSession(
    string WorkspaceId,
    string SessionId,
    string WorkspaceRelPath,
    string HostPath,
    SandboxPluginResolution? PluginResolution = null,
    IReadOnlyList<string>? Marketplaces = null,
    string? Image = null,
    string? ImageDigest = null,
    SandboxImageReport? ImageReport = null,
    string? WorkspaceWorkingDir = null,
    bool ReadOnlyEgress = false,
    string? OwnerThreadId = null
);

/// <summary>
/// Identifies the workspace a sandbox session is being requested for: the logical
/// <paramref name="Id"/> (the session-cache key) plus the optional directory leaf
/// (<paramref name="DirectoryRelPath"/>) the session mounts. A null/blank
/// <paramref name="DirectoryRelPath"/> falls back to the configured default workspace path.
/// <paramref name="Marketplaces"/> are the plugin-marketplace aliases this workspace enables;
/// when non-empty they drive the sandbox-create selection, otherwise the global
/// <see cref="SandboxGatewayOptions.Marketplaces"/> default applies.
/// </summary>
/// <param name="Id">Logical workspace key; part of the session-cache key.</param>
/// <param name="DirectoryRelPath">Workspace directory leaf to mount, or null for the configured default.</param>
/// <param name="Marketplaces">Marketplace aliases this workspace enables.</param>
/// <param name="PluginSelection">Which plugins, within the selected marketplaces, the session may
/// load. TRI-STATE and load-bearing: <see langword="null"/> means "no explicit selection — the
/// gateway loads all plugins" (every legacy workspace), an EMPTY list means "explicitly none", and a
/// non-empty list means exactly that subset. Never collapse null to empty on the way to the wire —
/// doing so silently disables every plugin for every workspace that never opted in.</param>
/// <param name="Env">
/// Per-sandbox environment variables for this workspace, already merged by the caller (see
/// <see cref="SandboxEnvRules.Merge"/>) — this record does not itself layer anything. <see langword="null"/>
/// or empty sends nothing on create. Only the workspace layer is known here: the 404-recreate path
/// (<see cref="SandboxSessionRegistry.GetOrCreateSessionAsync(WorkspaceRef, CancellationToken, SandboxCredential?)"/>'s
/// replacement-on-eviction branch) has no visibility into any later app-level layer, so a caller that
/// also wants an app layer applied must top the recreated session up itself via
/// <c>EnsureSessionEnvAsync</c> after acquiring it.
/// </param>
/// <param name="Image">Client image ref for the sandbox (gateway allow-list applies), or <see langword="null"/>
/// for the gateway default. See <see cref="SandboxCreateRequest.Image"/>.</param>
/// <param name="WorkingDir">Workspace-relative working directory for the sandbox, or <see langword="null"/> for
/// none. When set, the rest of the workspace is read-only for agents. See <see cref="SandboxCreateRequest.WorkingDir"/>.</param>
/// <param name="ReadOnlyEgress">True for a sandbox whose ADO and GitHub egress may only read: every allow rule that
/// reaches an ADO or GitHub host keeps only GET and HEAD, so a GitHub fetch (a POST) is refused too. Part of the
/// session-cache key, so a read-only thread and a normal thread
/// on the same workspace and app id never share a sandbox. A conversation property, not workspace
/// configuration: a ref rebuilt from the workspace catalog does not carry it, so every rebuild path pins it.</param>
/// <param name="OwnerThreadId">The conversation that owns a dedicated sandbox, or <see langword="null"/> for the
/// workspace's shared one. Part of the session-cache key, so no other conversation is ever handed this sandbox; it
/// lives until the conversation's delete
/// (<see cref="SandboxSessionRegistry.ReleaseOwnedSessionsAsync(string, CancellationToken)"/>) deletes it; a move only
/// retires it (<see cref="SandboxSessionRegistry.RetireOwnedSessionsAsync(string, CancellationToken)"/>). A conversation property
/// like <paramref name="ReadOnlyEgress"/>, and pinned on every rebuild path together with its
/// <paramref name="WorkingDir"/>.</param>
public sealed record WorkspaceRef(
    string Id,
    string? DirectoryRelPath = null,
    IReadOnlyList<string>? Marketplaces = null,
    IReadOnlyList<SandboxPluginRef>? PluginSelection = null,
    IReadOnlyDictionary<string, string>? Env = null,
    string? Image = null,
    string? WorkingDir = null,
    bool ReadOnlyEgress = false,
    string? OwnerThreadId = null
);

/// <summary>
/// A conversation's sandbox-established binding: the exact <see cref="WorkspaceRef"/> and creating
/// <see cref="SandboxCredential"/> a thread's workspace session was first opened with. This is the ONLY
/// authoritative signal that a conversation has an established sandbox workspace — it is published by the
/// agent pool exactly when a workspace-mode agent commits, and cleared when the agent is removed. It is
/// deliberately separate from <c>_sessionThreads</c> membership (which is populated only when sub-agent
/// options are present) and from the pool's private per-thread agent entry (which exists for every mode).
/// </summary>
/// <param name="WorkspaceRef">The workspace reference the thread's session was established for.</param>
/// <param name="Credential">The EFFECTIVE credential the session was established under (used for gateway
/// calls). An interactive caller's effective credential is the non-null process default, never null.</param>
/// <param name="CallerCredential">The ORIGINAL caller's credential — <c>null</c> for the interactive UI,
/// an app-id-bearing credential for an S2S caller. Provenance for the credential-conflict gate, kept
/// separate from <paramref name="Credential"/> so an interactive caller and an S2S caller that happens to
/// use the configured default app id are NOT conflated (mirrors <c>MultiTurnAgentPool.CallerCredential</c>).</param>
/// <param name="SessionId">Gateway session id embedded in the committed agent's MCP configuration, or
/// <c>null</c> for a non-sandbox/legacy binding that cannot be refreshed automatically.</param>
public sealed record SandboxEstablishedBinding(
    WorkspaceRef WorkspaceRef,
    SandboxCredential Credential,
    SandboxCredential? CallerCredential = null,
    string? SessionId = null
);

/// <summary>
/// The seam the agent pool uses to publish/clear a conversation's <see cref="SandboxEstablishedBinding"/>,
/// and to ask about its sandbox work, without holding a reference to the whole registry. Implemented by
/// <see cref="SandboxSessionRegistry"/>. Every operation is lock-free and safe to call while the pool holds
/// its per-thread lock.
/// </summary>
public interface ISandboxBindingSink
{
    /// <summary>Publishes (or replaces) the binding for <paramref name="threadId"/>.</summary>
    void PublishEstablishedBinding(string threadId, SandboxEstablishedBinding binding);

    /// <summary>Clears any binding for <paramref name="threadId"/>. Idempotent; never destroys a live session.</summary>
    void ClearEstablishedBinding(string threadId);

    /// <summary>
    /// Whether <paramref name="threadId"/> started a sandbox background task that has not yet reported its
    /// end. Its completion notice reaches the conversation only while the conversation is loaded (#830).
    /// </summary>
    bool HasPendingBackgroundTask(string threadId);
}

/// <summary>The outcome of resolving a conversation thread to its sandbox workspace session.</summary>
public enum SandboxSessionResolutionOutcome
{
    /// <summary>A live session for the conversation's workspace was resolved (or recreated in-process).</summary>
    Resolved,

    /// <summary>No sandbox binding exists for the thread (non-sandbox conversation, legacy metadata, or after a process restart). No session was created.</summary>
    NoSession,

    /// <summary>The caller's credential does not match the conversation's frozen creating identity.</summary>
    CredentialConflict,
}

/// <summary>
/// The result of <see cref="SandboxSessionRegistry.ResolveThreadWorkspaceSessionAsync"/>: the
/// <see cref="Outcome"/>, the resolved <see cref="Session"/> (only when
/// <see cref="SandboxSessionResolutionOutcome.Resolved"/>), and — on a
/// <see cref="SandboxSessionResolutionOutcome.CredentialConflict"/> — the existing and requested app ids
/// for diagnostics (never the keys).
/// </summary>
public sealed record SandboxSessionResolution(
    SandboxSessionResolutionOutcome Outcome,
    SandboxSession? Session,
    string? ExistingAppId,
    string? RequestedAppId
);

/// <summary>
/// Owns sandbox sessions for the sample app. Sessions are created lazily and exactly once per
/// workspace id. Application shutdown, when the DI container disposes this singleton, forgets them without deleting
/// them on the gateway (see <see cref="DisposeAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// v1 only ever requests the <c>"default"</c> workspace, which maps to the configured
/// <see cref="SandboxGatewayOptions.Workspace"/>. The <c>workspaceId</c> parameter is kept as the
/// seam for future per-request workspace switching.
/// </para>
/// <para>
/// Creation is single-flight: concurrent first-callers for the same (workspace id, caller app id)
/// pair share one in-flight POST via a cached <see cref="Lazy{T}"/>. A failed creation is evicted
/// so a later call can retry. Partitioning the cache by caller app id (not just workspace id)
/// ensures two different callers requesting the same logical workspace (e.g. two S2S identities,
/// or a caller and the interactive UI default) never collide on one shared session.
/// </para>
/// </remarks>
public sealed partial class SandboxSessionRegistry : IAsyncDisposable, ISandboxBindingSink, IWorkspaceFileBrowser
{
    /// <summary>
    /// Logical id of the default workspace, which maps to the configured
    /// <see cref="SandboxGatewayOptions.Workspace"/>. Also the seeded id used by the workspace store.
    /// </summary>
    public const string DefaultWorkspaceId = "default";

    /// <summary>
    /// Dedup-ledger target sentinel for a discovery that is NOT routed to a specific sub-agent —
    /// i.e. the fallback session fan-out and the boot-time root-file seed. Kept distinct from any
    /// real <c>agent_id</c> so the primary conversation and a sub-agent that enter the SAME
    /// directory each dedup independently (see <see cref="TryMarkDiscoverySeen(string, string, string, string)"/>).
    /// </summary>
    public const string SessionDiscoveryTarget = "__session__";

    /// <summary>
    /// Upper bound on the gateway session-liveness probe so a wedged gateway degrades to "assume
    /// alive" quickly rather than blocking the turn for the full shared-client timeout.
    /// </summary>
    private static readonly TimeSpan SessionLivenessProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a session stays trusted after the gateway last confirmed it alive, before the next
    /// acquisition probes again.
    /// </summary>
    /// <remarks>
    /// The probe is a synchronous gateway round-trip on EVERY workspace-agent session acquisition — once
    /// per turn, and under a sync-over-async call site it parks a thread-pool thread for the whole trip
    /// (issue #93). What it is looking for is idle eviction, which takes the gateway minutes; a session
    /// that answered seconds ago has not been evicted since. So within this window the answer is already
    /// known and the round-trip buys nothing. Deliberately far shorter than any plausible gateway idle
    /// timeout, so the worst case a stale window can cost is one extra recreate on the next acquisition —
    /// the same thing that happens today when a session is evicted between two probes.
    ///
    /// <para>
    /// The tradeoff this accepts: if the GATEWAY restarts inside the window, an acquisition can hand back
    /// a session the gateway no longer knows, and the caller sees the failure at first use instead of as a
    /// clean recreate here. That is bounded by this constant and is not a new failure mode — a gateway
    /// that dies immediately after a probe does the same thing today. Recovery is the pool's lifecycle
    /// refresh, not this registry: nothing here re-probes a session on a schedule, and deliberately so.
    /// </para>
    /// </remarks>
    private static readonly TimeSpan SessionLivenessFreshness = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Per-credential control-plane clients (issue #191): one <see cref="SandboxClient"/> per
    /// distinct app credential, resolved and cached by <see cref="ClientFor"/>. Each client is
    /// KEYLESS — it stamps only the app id — because a per-caller app KEY is an opaque, gateway-
    /// validated string that the SDK's base64 <c>ClientSecret</c> validation would reject; the key
    /// is instead stamped verbatim downstream by a per-credential <see cref="GatewayAuthHandler"/>.
    /// All clients BORROW the one shared <see cref="_httpClient"/> transport through a cloning
    /// forwarding handler, so they share its connection pool (and, in tests, its recording handler).
    /// Keyed by the full (AppId, AppKey) credential so a rotated key yields a fresh client.
    /// </summary>
    private readonly ConcurrentDictionary<(string AppId, string AppKey), SandboxClientEntry> _clients = new();

    /// <summary>
    /// Serializes every <see cref="_clients"/> get-or-create, per-credential session refcount mutation,
    /// and eviction, so a concurrent create can never resurrect (or keep using) an entry that a last-
    /// session destroy is evicting/disposing. The (rare, brief) client construction happens under it too;
    /// the actual <see cref="IDisposable.Dispose"/> is always performed OUTSIDE the lock.
    /// </summary>
    private readonly object _clientsLock = new();

    /// <summary>
    /// A cached per-credential client plus the dedicated transport it borrows through, REF-COUNTED by the
    /// number of live sessions created under that credential. When the last session under an (AppId, AppKey)
    /// is destroyed the entry is evicted and its transport disposed, so credential rotation / high-cardinality
    /// credentials cannot grow <see cref="_clients"/> monotonically. <see cref="SessionRefCount"/> is guarded
    /// by <see cref="_clientsLock"/>.
    /// </summary>
    private sealed class SandboxClientEntry(SandboxClient client, HttpClient transport)
    {
        public SandboxClient Client { get; } = client;

        public HttpClient Transport { get; } = transport;

        public int SessionRefCount { get; set; }
    }

    /// <summary>
    /// Sandbox sessions, partitioned by the (workspace id, caller app id) pair — see the class
    /// remarks — so two different callers requesting the SAME logical workspace never collide on
    /// one shared session. Keyed by the <c>AppId</c> only, NEVER the secret <c>AppKey</c>. The third
    /// part, <see cref="WorkspaceRef.ReadOnlyEgress"/>, keeps a read-only-egress sandbox apart from the
    /// normal one on the same workspace and app id: the two have different network rules. The
    /// default equality comparer for the value tuple already compares each string element with
    /// ordinal equality, so no explicit comparer is needed.
    /// </summary>
    private readonly ConcurrentDictionary<
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId),
        Lazy<Task<SandboxSession>>
    > _sessions = new();

    /// <summary>
    /// Sub-agent binding (template source + agent factory) the loop uses to populate the Agent
    /// tool's <c>subagent_type</c> enum and that the context-discovery webhook mutates when the
    /// gateway reports a newly discovered subagent.
    /// </summary>
    /// <remarks>
    /// Keyed by gateway session id and THEN by conversation (agent-pool thread) id. All
    /// conversations share ONE sandbox session (v1 always uses the <c>"default"</c> workspace),
    /// but each conversation owns its OWN catalog source so a sub-agent discovered/registered
    /// while one conversation is live does not bleed into a NEW conversation that starts later.
    /// The outer key is the session id (what the webhook carries) so it can fan a discovery out to
    /// every conversation currently live on that session.
    /// </remarks>
    private readonly ConcurrentDictionary<
        string,
        ConcurrentDictionary<string, SubAgentSessionBinding>
    > _subAgentBindings = new(StringComparer.Ordinal);

    /// <summary>
    /// Reverse map from gateway session id to the <see cref="SandboxSession"/> it represents.
    /// Populated by <see cref="CreateSessionAsync"/> after a session is created so a caller that
    /// knows only the session id (the context-discovery webhook, the env applier, diagnostics) can
    /// resolve the session through <see cref="TryGetSessionById"/>, and so
    /// <see cref="ToWorkspaceRelativePath"/> can strip the session's <c>HostPath</c>.
    /// </summary>
    private readonly ConcurrentDictionary<string, SandboxSession> _sessionsById = new(StringComparer.Ordinal);

    /// <summary>
    /// Session id → set of agent-pool thread ids currently routed to that session. The
    /// context-discovery webhook uses this to fan an injected message out to every live thread
    /// when the gateway delivers a context_file. Membership is added by <see cref="RegisterThread"/>
    /// (called after the session/binding are wired) and removed by <see cref="UnregisterThread"/>
    /// (called from the pool's thread-removed notifier — NOT from a mode switch, which preserves
    /// the same threadId and therefore must continue routing).
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _sessionThreads = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Per-session dedup ledger of <c>(kind, path)</c> tuples the gateway has already delivered.
    /// Gateways may retry the same discovery on transient failure or when the workspace mount
    /// re-emits an event; without this gate the injector would inject the same context file
    /// twice into the same thread. No TTL — entries are scoped to the registry lifetime, cleared
    /// on <see cref="DisposeAsync"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _discoverySeen = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Per-session ledger of unified-webhook <c>event_id</c>s already accepted (gateway ADR 0043): the
    /// gateway delivers at least once and retries a notification once, with the same
    /// <c>Idempotency-Key</c> (<c>session_id/event_id</c>). Same lifetime as <see cref="_discoverySeen"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _webhookEventsSeen = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Per-session map of a primary agent's background task id to the conversation that started it. The
    /// primary sends no agent id, so the gateway's <c>task_completed</c> for it carries <c>""</c> and only this
    /// map says which conversation to tell. Same lifetime as <see cref="_webhookEventsSeen"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _backgroundTaskOwners = new(
        StringComparer.Ordinal
    );

    private readonly SandboxGatewayLifetime _gateway;
    private readonly SandboxGatewayOptions _options;
    private readonly ILogger<SandboxSessionRegistry> _logger;
    private readonly HttpClient _httpClient;
    private readonly AuthOptions _authOptions;
    private readonly SessionSecretStore _sessionSecretStore;
    private readonly PredefinedKeyRegistry? _predefinedKeys;
    private readonly SandboxCredential _defaultCredential;
    private readonly MultiTurnLifecycleServices _lifecycle;

    /// <summary>
    /// Re-reads a workspace's CURRENT configuration just before a session is recreated after the
    /// gateway forgot it. Null (every construction site that does not own a workspace store) keeps
    /// the pre-existing behaviour of recreating from the caller's captured ref. See the constructor's
    /// <c>reloadWorkspaceRef</c> parameter for why the captured ref is not good enough.
    /// </summary>
    private readonly Func<string, CancellationToken, Task<WorkspaceRef?>>? _reloadWorkspaceRef;

    /// <summary>
    /// Clock behind the liveness freshness window (<see cref="SessionLivenessFreshness"/>). Injected so a
    /// test drives the expiry rather than sleeping through it.
    /// </summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// TEST-ONLY seam, fired inside <c>CreateSessionAsync</c> after the gateway has created the remote
    /// session but BEFORE its secret is persisted. Null in production, and the only cost on that path
    /// is a null check.
    /// </summary>
    /// <remarks>
    /// That window is bounded on both sides by non-yielding statements, so a cancellation can never be
    /// landed in it from outside — yet it is exactly the window whose rollback (best-effort destroy of
    /// the just-created remote session plus removal of the two map entries this attempt added) has no
    /// other way to be exercised. Cancelling before the call only proves nothing was created; only a
    /// hook here proves the created session is torn down again.
    /// </remarks>
    internal Func<SandboxSession, Task>? AfterGatewayCreateBeforeSecretPersistForTest;

    private bool _disposed;

    /// <summary>
    /// Credential the session with a given gateway session id was CREATED with, so contextless
    /// paths (liveness probe, destroy, discovery) resolve the same credential the session was
    /// opened under instead of the process-wide default. Populated by <see cref="CreateSessionAsync"/>
    /// and cleared wherever <see cref="_sessionsById"/> is cleared.
    /// </summary>
    private readonly ConcurrentDictionary<string, SandboxCredential> _sessionCredentials = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, SandboxMcpSessionContext> _sessionMcpContexts = new(
        StringComparer.Ordinal
    );

    internal bool TryGetMcpContext(string sessionId, out SandboxMcpSessionContext? context) =>
        _sessionMcpContexts.TryGetValue(sessionId, out context);

    internal bool IsCurrentMcpContext(string sessionId, SandboxMcpSessionContext context) =>
        !_disposed && _sessionMcpContexts.TryGetValue(sessionId, out var current) && ReferenceEquals(current, context);

    /// <summary>
    /// When each live session was last confirmed alive by a gateway probe, as UTC ticks. Read by
    /// <see cref="IsRecentlyVerified"/> to skip the per-acquisition liveness probe inside
    /// <see cref="SessionLivenessFreshness"/>; written only by <see cref="MarkSessionVerified"/>. Entries
    /// are removed per-session by <c>EvictSessionStateAsync</c> and en masse by <c>DisposeAsync</c>, which
    /// together are every path that drops a session — a per-session-id map left growing across a
    /// long-lived process is a leak, and a stale entry for a REUSED id would suppress a probe that ought
    /// to run. Neither is currently reachable (ids are gateway-allocated and never reissued), so this is
    /// upheld as a contract rather than as a fix for an observed bug.
    /// </summary>
    /// <remarks>
    /// A side map rather than a field on <see cref="SandboxSession"/> or a wrapper around the cached
    /// <see cref="Lazy{T}"/>: four call sites do reference-identity surgery on the
    /// <see cref="_sessions"/> values, and this is bookkeeping about a probe, not part of the session's
    /// identity. Only a genuine gateway confirmation stamps it — the probe's "assume alive" degradation
    /// on a transient failure deliberately does not, so a flaky gateway can never be mistaken for a
    /// verified one and buy itself a full freshness window.
    /// </remarks>
    private readonly ConcurrentDictionary<string, long> _sessionVerifiedAtUtcTicks = new(StringComparer.Ordinal);

    /// <summary>
    /// A conversation thread's sandbox-established binding (workspace ref + creating credential), the
    /// authoritative "this conversation has a sandbox workspace" signal. Published by the agent pool on a
    /// successful workspace-mode agent commit and cleared on agent removal (see
    /// <see cref="ISandboxBindingSink"/>). Kept across gateway eviction (so the browser can recreate the
    /// same durable workspace in-process) and NEVER persisted. Independent of <see cref="_sessionThreads"/>
    /// and of the pool's private agent entry.
    /// </summary>
    private readonly ConcurrentDictionary<string, SandboxEstablishedBinding> _establishedBindings = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Sessions that have been committed but whose <see cref="LifecycleEventTypes.SandboxCreated"/>
    /// event has not yet been published, keyed by gateway session id.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The event is deliberately NOT published from <see cref="CreateSessionAsync"/>: that method
    /// runs inside the single-flight <see cref="Lazy{T}"/> that every concurrent caller for the same
    /// (workspace id, app id) pair awaits, so publishing there would put a subscriber's latency
    /// directly in front of session creation. Instead the create leaves the finished payload here and
    /// <see cref="AwaitAndEvictOnFailureAsync"/> — which runs after the shared task has completed and
    /// holds nothing — takes it and publishes.
    /// </para>
    /// <para>
    /// The hand-off is also what makes the event fire exactly once. Concurrent callers all reach the
    /// drain, but only one <c>TryRemove</c> wins, so N waiters on one creation still produce one
    /// event. A cache hit stashes nothing, and a create that fails or rolls back never reaches the
    /// stash, so neither produces one either.
    /// </para>
    /// <para>
    /// Nothing is stashed at all unless a real subscriber is attached, so a host that observes
    /// nothing pays no allocation and the map stays permanently empty.
    /// </para>
    /// </remarks>
    private readonly ConcurrentDictionary<string, SandboxCreatedPayload> _unreportedCreations = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// The dead session a given (workspace id, app id) slot is about to replace, recorded by
    /// <see cref="InvalidateSessionAsync"/> and consumed by the very next
    /// <see cref="CreateSessionAsync"/> for that slot.
    /// </summary>
    /// <remarks>
    /// Only <see cref="InvalidateSessionAsync"/> — the gateway-evicted-it path — writes here.
    /// A deliberate destroy is not a replacement: the workspace was torn down, and a later create for
    /// the same id is a first session, not a successor. Whichever caller's create wins the race for
    /// an invalidated slot claims the marker, so the linkage follows the replacement rather than the
    /// caller that noticed the eviction.
    /// </remarks>
    private readonly ConcurrentDictionary<
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId),
        string
    > _replacedSessions = new();

    /// <summary>
    /// Initialises the registry.
    /// </summary>
    /// <param name="gateway">Gateway lifetime, used for the base URL.</param>
    /// <param name="options">Strongly-typed gateway configuration.</param>
    /// <param name="logger">Logger for session diagnostics.</param>
    /// <param name="httpClient">Client used to create and destroy sandbox sessions.</param>
    /// <param name="authOptions">OAuth auth-provider configuration; drives the optional
    /// <c>auth_providers</c>/<c>network</c> blocks sent on sandbox creation.</param>
    /// <param name="sessionSecretStore">Per-session webhook secret store; each created session's
    /// secret is persisted here and attached to each auth provider. SECRET — never logged.</param>
    /// <param name="predefinedKeys">Optional predefined-egress-key registry; when supplied, each
    /// configured entry contributes a webhook auth-provider + host-scoped allow rule. Null (the
    /// headless daemon and every test that does not exercise egress keys) emits none — fail-closed.</param>
    /// <param name="lifecycle">Where committed session creations are reported. Null — every existing
    /// construction site — observes nothing and costs nothing. Pass the SAME bundle the process's
    /// agent loops were given: the sequence allocator inside it owns the producer epoch, and a
    /// registry with its own allocator would number its sandbox streams under an epoch no subscriber
    /// could line up with the thread streams beside them.</param>
    /// <param name="reloadWorkspaceRef">Optional hook used ONLY when a session has to be recreated
    /// after the gateway forgot it, to re-read the workspace's CURRENT configuration first. A
    /// long-lived agent holds the <see cref="WorkspaceRef"/> it was built with; recreating from that
    /// captured value would resurrect the marketplace/plugin selection as it stood then and make a
    /// user's later edit look discarded. Returning <see langword="null"/> (workspace deleted) and
    /// passing no hook at all both fall back to the caller's ref, which is the pre-existing
    /// behaviour every other construction site keeps.</param>
    /// <param name="timeProvider">Clock behind the liveness freshness window (<see cref="SessionLivenessFreshness"/>).
    /// Defaults to <see cref="TimeProvider.System"/>; a test injects one so it can expire the window
    /// without sleeping.</param>
    /// <param name="ownedSandboxes">Where each conversation's dedicated sandboxes are remembered across restarts
    /// (see <see cref="IOwnedSandboxStore"/>). Null keeps them in memory only: a restarted host then creates a fresh
    /// one and cannot reach the old one, which is every construction site's behaviour before it.</param>
    public SandboxSessionRegistry(
        SandboxGatewayLifetime gateway,
        SandboxGatewayOptions options,
        ILogger<SandboxSessionRegistry> logger,
        HttpClient httpClient,
        AuthOptions authOptions,
        SessionSecretStore sessionSecretStore,
        PredefinedKeyRegistry? predefinedKeys = null,
        MultiTurnLifecycleServices? lifecycle = null,
        Func<string, CancellationToken, Task<WorkspaceRef?>>? reloadWorkspaceRef = null,
        TimeProvider? timeProvider = null,
        IOwnedSandboxStore? ownedSandboxes = null
    )
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownedSandboxes = ownedSandboxes;
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _authOptions = authOptions ?? throw new ArgumentNullException(nameof(authOptions));
        _sessionSecretStore = sessionSecretStore ?? throw new ArgumentNullException(nameof(sessionSecretStore));
        _predefinedKeys = predefinedKeys;
        _lifecycle = lifecycle ?? MultiTurnLifecycleServices.Disabled;
        _reloadWorkspaceRef = reloadWorkspaceRef;
        // Non-null default even when no key is configured: contextless paths (liveness/destroy on
        // a session with no side-table entry) always resolve to a credential, never null. An empty
        // AppKey is exactly the keyless AUTH_ENFORCE=off dev path.
        _defaultCredential = new SandboxCredential(_options.AppId, _options.AppKey ?? string.Empty);
    }

    /// <summary>
    /// The process-wide default credential (from configured <c>AppId</c>/<c>AppKey</c>) an interactive
    /// caller's session is established under when no per-request caller credential was supplied. Exposed so
    /// the app can stage a binding with the SAME effective credential the registry itself would resolve.
    /// </summary>
    public SandboxCredential DefaultCredential => _defaultCredential;

    /// <inheritdoc />
    public void PublishEstablishedBinding(string threadId, SandboxEstablishedBinding binding)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(binding);
        // Last-writer-wins under the pool's per-thread lock; a mode switch that establishes a new binding
        // replaces the prior one atomically with the pool's agent-entry commit.
        _establishedBindings[threadId] = binding;
    }

    /// <inheritdoc />
    public void ClearEstablishedBinding(string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        // Clearing a binding only forgets the browse-resolution hint; it never destroys the shared
        // (workspaceId, appId) gateway session, which other conversations may still be using.
        _ = _establishedBindings.TryRemove(threadId, out _);
    }

    /// <summary>
    /// Reads the established binding for <paramref name="threadId"/>, if the thread has one. A
    /// read-only companion to <see cref="PublishEstablishedBinding"/> for callers that need to know
    /// which caller a conversation belongs to — notably lifecycle owner resolution (ADR 0005), where
    /// <see cref="SandboxEstablishedBinding.CallerCredential"/> is the authoritative answer to "whose
    /// conversation is this?".
    /// </summary>
    /// <param name="threadId">The conversation thread to look up.</param>
    /// <param name="binding">The binding when one exists; otherwise <c>null</c>.</param>
    /// <returns><c>true</c> when the thread has an established binding.</returns>
    public bool TryGetEstablishedBinding(string? threadId, out SandboxEstablishedBinding? binding)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            binding = null;
            return false;
        }

        return _establishedBindings.TryGetValue(threadId, out binding);
    }

    /// <summary>
    /// Resolves a conversation thread to a LIVE sandbox workspace session WITHOUT ever provisioning a
    /// first-time session, for the file-browser surface. Resolution is driven solely by the thread's
    /// <see cref="SandboxEstablishedBinding"/>:
    /// <list type="bullet">
    /// <item>No binding ⇒ <see cref="SandboxSessionResolutionOutcome.NoSession"/> and NO gateway call (a
    /// non-sandbox conversation, legacy metadata without a workspace, or a process restart).</item>
    /// <item>Binding whose workspace id does not match the conversation's persisted workspace id ⇒
    /// <see cref="SandboxSessionResolutionOutcome.NoSession"/> (defensive; the persisted workspace is
    /// authoritative).</item>
    /// <item>A caller identity whose provenance differs from the binding's original creating caller ⇒
    /// <see cref="SandboxSessionResolutionOutcome.CredentialConflict"/>. Provenance is compared raw and
    /// nullable (null = interactive UI), symmetric with <c>MultiTurnAgentPool</c>: a null caller conflicts
    /// with an S2S-owned binding (and vice versa), an interactive caller is NOT the same as an explicit
    /// caller that reuses the default app id, and only a matching identity (or null-vs-null) passes.</item>
    /// <item>Otherwise the binding's own workspace ref + credential resolve (or recreate in-process, same
    /// identity, durable workspace) a live session ⇒ <see cref="SandboxSessionResolutionOutcome.Resolved"/>.</item>
    /// </list>
    /// </summary>
    public Task<SandboxSessionResolution> ResolveThreadWorkspaceSessionAsync(
        string threadId,
        string persistedWorkspaceId,
        SandboxCredential? requestCredential,
        CancellationToken ct = default
    ) => ResolveThreadWorkspaceSessionCoreAsync(threadId, persistedWorkspaceId, requestCredential, ct);

    /// <summary>
    /// Resolves a thread's live workspace session for IN-PROCESS BACKGROUND work that has no caller.
    /// Identical to <see cref="ResolveThreadWorkspaceSessionAsync"/> except that the cross-actor
    /// provenance comparison is skipped, because there is no actor to compare against.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The comparison is skipped, not passed.</b> There is no credential that would satisfy it: a
    /// background drain has no inbound request to borrow one from, and the binding's owning app id
    /// is precisely the thing this method must not require the caller to already know. Synthesising
    /// the owner's credential to hand back to the check would be the same code with a lie in the
    /// middle — the honest statement is that provenance is not applicable here.
    /// </para>
    /// <para>
    /// <b>Why that is safe, stated as a condition rather than as trust.</b> The provenance rule
    /// answers "may THIS caller use the session another caller established?". It is meaningful only
    /// when a caller exists. Every request-handling path has one — including the interactive UI,
    /// whose <c>null</c> is a provenance and not an absence, which is exactly why null conflicts
    /// with an S2S-owned binding rather than matching everything. This method exists for the one
    /// shape that is not a caller at all: host code writing a thread's own data into that thread's
    /// own workspace, off any request. That is why it is a separate method and not a nullable flag
    /// on the existing one — a flag would sit on the request path, one bad default away from
    /// disabling the cross-actor guard for real callers, whereas an unreferenced method cannot be
    /// reached by accident.
    /// </para>
    /// <para>
    /// <b>It grants no reach the owner did not already have.</b> The gateway call below uses
    /// <c>binding.Credential</c> — the session's own stored credential — in both methods, so no new
    /// privilege is minted; the workspace-id match against the persisted conversation still applies,
    /// so a stale binding after a workspace switch is still refused; and a thread with no binding
    /// still resolves to <see cref="SandboxSessionResolutionOutcome.NoSession"/>. The single
    /// behavioural difference is that an absent caller is no longer mistaken for a mismatched one.
    /// </para>
    /// </remarks>
    /// <param name="threadId">The conversation whose session is wanted.</param>
    /// <param name="persistedWorkspaceId">The conversation's authoritative persisted workspace id.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<SandboxSessionResolution> ResolveThreadWorkspaceSessionForBackgroundAsync(
        string threadId,
        string persistedWorkspaceId,
        CancellationToken ct = default
    ) => ResolveThreadWorkspaceSessionCoreAsync(threadId, persistedWorkspaceId, null, ct, compareProvenance: false);

    private async Task<SandboxSessionResolution> ResolveThreadWorkspaceSessionCoreAsync(
        string threadId,
        string persistedWorkspaceId,
        SandboxCredential? requestCredential,
        CancellationToken ct,
        bool compareProvenance = true
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);

        if (!_establishedBindings.TryGetValue(threadId, out var binding))
        {
            return new SandboxSessionResolution(SandboxSessionResolutionOutcome.NoSession, null, null, null);
        }

        // The persisted conversation workspace is authoritative: a binding for a different workspace id is
        // not a match (guards a stale binding after a workspace switch).
        if (
            !string.IsNullOrWhiteSpace(persistedWorkspaceId)
            && !string.Equals(binding.WorkspaceRef.Id, persistedWorkspaceId, StringComparison.Ordinal)
        )
        {
            return new SandboxSessionResolution(SandboxSessionResolutionOutcome.NoSession, null, null, null);
        }

        // Compare PROVENANCE, not just the effective app id: the binding remembers the ORIGINAL caller
        // identity (null for the interactive UI; an app id for an S2S caller — even when that app id equals
        // the configured default). A null interactive request matches only a null-owned binding; an S2S
        // request matches only its own app-id-owned binding. This mirrors MultiTurnAgentPool's cross-actor
        // guard exactly, so an interactive caller and an explicit caller that happens to use the default app
        // id are never conflated. The effective binding.Credential is still what the gateway call uses.
        var ownerAppId = binding.CallerCredential?.AppId;
        var callerAppId = requestCredential?.AppId;
        if (compareProvenance && !string.Equals(ownerAppId, callerAppId, StringComparison.Ordinal))
        {
            return new SandboxSessionResolution(
                SandboxSessionResolutionOutcome.CredentialConflict,
                null,
                ownerAppId,
                callerAppId
            );
        }

        var session = await GetOrCreateLiveSessionAsync(binding.WorkspaceRef, ct, binding.Credential)
            .ConfigureAwait(false);
        return new SandboxSessionResolution(SandboxSessionResolutionOutcome.Resolved, session, ownerAppId, callerAppId);
    }

    /// <summary>
    /// Resolves the credential a gateway request for <paramref name="sessionId"/> should use: the
    /// credential the session was created with, when known, otherwise the process-wide default.
    /// Background/contextless call sites (liveness probe, destroy, discovery) have no ambient
    /// caller identity, so they always resolve through this lookup rather than reading
    /// <see cref="_options"/> directly.
    /// </summary>
    private SandboxCredential CredentialFor(string sessionId) =>
        _sessionCredentials.TryGetValue(sessionId, out var credential) ? credential : _defaultCredential;

    /// <summary>
    /// Resolves (and caches) the credential-scoped <see cref="SandboxClient"/> for
    /// <paramref name="credential"/>. Every gateway control-plane call routes through here so a
    /// single seam owns the per-credential client lifetime. The client is KEYLESS: it stamps only
    /// <c>X-Sbx-App-Id</c> (from the credential's app id, also carried as the wire <c>app.id</c>);
    /// the opaque per-app KEY is stamped verbatim downstream by a per-credential
    /// <see cref="GatewayAuthHandler"/>. Routing the key through the SDK's <c>ClientSecret</c> would
    /// fail-fast on a non-base64 dev key that the gateway itself would accept, so the SDK never sees
    /// it. All clients borrow the one shared <see cref="_httpClient"/> transport via a cloning
    /// forwarding handler, so the connection pool (and, in tests, the recording handler) is shared
    /// and no caller's key ever lands on a shared client's default headers.
    /// </summary>
    private SandboxClient ClientFor(SandboxCredential credential)
    {
        lock (_clientsLock)
        {
            return GetOrCreateClientEntryLocked(credential).Client;
        }
    }

    /// <summary>
    /// How far the per-credential transport's own <see cref="HttpClient.Timeout"/> sits ABOVE the SDK's
    /// <see cref="SandboxClientOptions.TransportTimeout"/>. Strictly positive so the SDK's linked budget
    /// always expires first and the caller sees <see cref="SandboxErrorKind.TransportTimeout"/> (with its
    /// operationId) rather than a race between two deadlines set to the same instant.
    /// </summary>
    private static readonly TimeSpan TransportBackstopMargin = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The <see cref="SandboxClientOptions.TransportTimeout"/> every per-credential client gets: the budget of ONE
    /// gateway call (create, version probe, destroy), enforced by the SDK through a linked token. Borrowed from the
    /// shared client's configured timeout (default 100s) so behaviour matches the pre-SDK path, and 100s when that
    /// timeout is infinite/unset. Internal so a host's composition test can read the value its registration produced.
    /// </summary>
    internal TimeSpan TransportBudget =>
        _httpClient.Timeout > TimeSpan.Zero ? _httpClient.Timeout : TimeSpan.FromSeconds(100);

    /// <summary>Resolves (creating on first use) the per-credential client entry. Caller MUST hold <see cref="_clientsLock"/>.</summary>
    private SandboxClientEntry GetOrCreateClientEntryLocked(SandboxCredential credential)
    {
        var key = (credential.AppId, credential.AppKey);
        if (_clients.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var serverAddress = new Uri(_gateway.GatewayBaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        var transportTimeout = TransportBudget;
        var options = new SandboxClientOptions(
            serverAddress,
            credential.AppId,
            clientSecret: string.Empty,
            executionTimeout: TimeSpan.FromMinutes(5),
            transportTimeout: transportTimeout,
            allowInsecureDevelopmentTransport: true
        );
        // Pipeline: GatewayAuthHandler stamps the per-caller app key verbatim (idempotent, gated on a
        // configured key), then the forwarding handler clones the request onto the shared borrowed
        // transport. The per-credential HttpClient owns ONLY this pipeline — disposing it never disposes
        // the shared transport.
        var pipeline = new GatewayAuthHandler(credential.AppId, credential.AppKey)
        {
            InnerHandler = new SharedTransportForwardingHandler(_httpClient),
        };
        // This client's OWN Timeout is a BACKSTOP, not the budget. The SDK enforces TransportTimeout with
        // a CancellationToken linked into every one of its four send sites, deliberately NOT through
        // HttpClient.Timeout (mutating a borrowed client's Timeout would hit every other caller of it), so
        // the deadline that should fire is always the SDK's. Left at .NET's 100s default this is a second,
        // UNCOUPLED deadline: it silently caps any configured budget above 100s, and when it wins it throws
        // a bare TaskCanceledException instead of the SDK's SandboxException(TransportTimeout) — the one
        // that carries the operationId a caller needs to re-poll a command that has already run. Deriving
        // it from the same budget, plus a margin, makes the two numbers unable to disagree.
        //
        // Bounded rather than Timeout.InfiniteTimeSpan: infinite is only safe while every send arms the
        // SDK's linked budget (all four do today), and that is a property of the SDK this class does not
        // own. A finite backstop keeps a send that ever escapes that budget recoverable instead of hung.
        var transport = new HttpClient(pipeline, disposeHandler: true)
        {
            Timeout = transportTimeout + TransportBackstopMargin,
        };
        var client = new SandboxClient(options, transport);
        var entry = new SandboxClientEntry(client, transport);
        _clients[key] = entry;
        return entry;
    }

    /// <summary>
    /// Resolves the per-credential client AND pins it by RESERVING a session refcount, atomically under
    /// <see cref="_clientsLock"/> — so a concurrent last-session destroy cannot decrement to zero and
    /// dispose the transport while a create is still using it. The caller MUST either commit the
    /// reservation (on success it becomes the new session's refcount) or release it via
    /// <see cref="DecrementSessionRefAndMaybeDispose"/> on failure.
    /// </summary>
    private SandboxClient AcquireClientForSession(SandboxCredential credential)
    {
        lock (_clientsLock)
        {
            var entry = GetOrCreateClientEntryLocked(credential);
            entry.SessionRefCount++;
            return entry.Client;
        }
    }

    /// <summary>
    /// Decrements the session refcount of <paramref name="credential"/>'s client entry; when it reaches
    /// zero the entry is evicted from <see cref="_clients"/> and its client + transport disposed (OUTSIDE
    /// the lock). Called once per session that goes away (explicit destroy or gateway eviction).
    /// </summary>
    private void DecrementSessionRefAndMaybeDispose(SandboxCredential credential)
    {
        SandboxClientEntry? toDispose = null;
        lock (_clientsLock)
        {
            var key = (credential.AppId, credential.AppKey);
            if (_clients.TryGetValue(key, out var entry))
            {
                entry.SessionRefCount--;
                if (entry.SessionRefCount <= 0)
                {
                    _ = _clients.TryRemove(key, out _);
                    toDispose = entry;
                }
            }
        }

        if (toDispose is not null)
        {
            toDispose.Client.Dispose();
            toDispose.Transport.Dispose();
        }
    }

    /// <summary>Test-only: the number of live per-credential client entries currently cached. Used to assert refcount eviction.</summary>
    internal int PerCredentialClientCount
    {
        get
        {
            lock (_clientsLock)
            {
                return _clients.Count;
            }
        }
    }

    /// <summary>
    /// Test-only: the <see cref="HttpClient.Timeout"/> of every cached per-credential transport. Used to
    /// assert that this backstop is derived from the configured budget rather than left at .NET's 100s
    /// default — a value no other seam exposes, because the SDK never reads it.
    /// </summary>
    internal IReadOnlyList<TimeSpan> PerCredentialTransportTimeouts
    {
        get
        {
            lock (_clientsLock)
            {
                return [.. _clients.Values.Select(entry => entry.Transport.Timeout)];
            }
        }
    }

    /// <summary>
    /// Forwards each per-credential SDK request onto the ONE shared borrowed <see cref="HttpClient"/>
    /// transport. The request is CLONED first because a single <see cref="HttpRequestMessage"/> can
    /// not be sent through two <see cref="HttpClient"/> instances (the outer per-credential client
    /// and this shared one) — the second send throws "request already sent". Cloning lets every
    /// per-credential client share the shared client's connection pool (and, in tests, its recording
    /// handler) while the per-credential pipeline still stamps the caller's opaque app key. Never
    /// disposes the shared transport: it is borrowed and the registry owns its lifetime.
    /// </summary>
    private sealed class SharedTransportForwardingHandler(HttpClient shared) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var clone = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version,
                VersionPolicy = request.VersionPolicy,
            };
            foreach (var header in request.Headers)
            {
                _ = clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (request.Content is not null)
            {
                var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var content = new ByteArrayContent(bytes);
                foreach (var header in request.Content.Headers)
                {
                    _ = content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                clone.Content = content;
            }

            // Forward on ResponseHeadersRead (NOT the default ResponseContentRead): buffering must defer to
            // the OUTER per-credential HttpClient, which already picks the right completion per call — the
            // SDK streams file/artifact downloads under its 64 MiB cap via ResponseHeadersRead, and fully
            // buffers only the small JSON control-plane bodies. Buffering here would fully read the body
            // before the SDK's cap could bound it, defeating the cap on the daemon's borrowed-transport
            // path. The outer caller owns the returned response's lifetime (its `using` disposes it,
            // releasing this shared client's pooled connection); the clone is never disposed early.
            return await shared
                .SendAsync(clone, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Back-compat overload that creates (or returns) the session for <paramref name="workspaceId"/>
    /// using the configured default workspace directory. Equivalent to passing a
    /// <see cref="WorkspaceRef"/> with a null directory.
    /// </summary>
    /// <param name="workspaceId">Logical workspace key.</param>
    /// <param name="ct">Cancellation token observed by the creating call.</param>
    /// <param name="credential">Caller credential to create the session under; <c>null</c>
    /// (interactive/daemon callers) resolves to the process-wide default. See the
    /// <see cref="GetOrCreateSessionAsync(WorkspaceRef, CancellationToken, SandboxCredential?)"/>
    /// overload for how this drives the session-cache partition.</param>
    public Task<SandboxSession> GetOrCreateSessionAsync(
        string workspaceId = DefaultWorkspaceId,
        CancellationToken ct = default,
        SandboxCredential? credential = null
    )
    {
        return GetOrCreateSessionAsync(new WorkspaceRef(workspaceId), ct, credential);
    }

    /// <summary>Returns an already-created default-caller session without starting a sandbox.</summary>
    /// <remarks>Only the normal (not read-only-egress) slot: callers are host-side readers.</remarks>
    public SandboxSession? TryGetExistingSession(string workspaceId) => TryGetExistingSession(workspaceId, false);

    /// <summary>
    /// Returns an already-created default-caller session in the given slot without starting a sandbox. A thread
    /// provisioned with read-only egress (<see cref="WorkspaceRef.ReadOnlyEgress"/>) runs in the read-only slot,
    /// so a reader answering for one thread passes that thread's flag.
    /// </summary>
    public SandboxSession? TryGetExistingSession(string workspaceId, bool readOnlyEgress) =>
        TryGetExistingSession(workspaceId, readOnlyEgress, ownerThreadId: null);

    /// <summary>
    /// As <see cref="TryGetExistingSession(string, bool)"/>, for the slot of the conversation that owns a dedicated
    /// sandbox (<see cref="WorkspaceRef.OwnerThreadId"/>), or the workspace's shared slot when
    /// <paramref name="ownerThreadId"/> is <see langword="null"/>. Never creates one.
    /// </summary>
    public SandboxSession? TryGetExistingSession(string workspaceId, bool readOnlyEgress, string? ownerThreadId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var key = (workspaceId, _defaultCredential.AppId, readOnlyEgress, ownerThreadId);
        return _sessions.TryGetValue(key, out var lazy) && lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully
            ? lazy.Value.Result
            : null;
    }

    /// <summary>
    /// Returns the sandbox session for <paramref name="workspaceRef"/>, creating it on first use.
    /// The cache is keyed by (<see cref="WorkspaceRef.Id"/>, the effective caller app id); on first
    /// creation the mounted directory is resolved from <see cref="WorkspaceRef.DirectoryRelPath"/>
    /// (null/blank → configured default). Concurrent first-callers for the SAME (workspace id, app
    /// id) pair share a single creation; subsequent callers for that pair get the cached session
    /// (subsequent directory values are ignored — the first creation wins). A different
    /// <paramref name="credential"/> for the same <see cref="WorkspaceRef.Id"/> is a DIFFERENT
    /// cache entry — it creates (and owns) its own gateway session rather than sharing one.
    /// </summary>
    /// <param name="workspaceRef">The workspace identity + directory to mount.</param>
    /// <param name="ct">
    /// Cancellation token of the caller. When it is already cancelled and nothing is cached for the key, no
    /// creation starts and the returned task is cancelled. A creation already cached is shared, so it is never
    /// cancelled or failed by this token.
    /// </param>
    /// <param name="credential">Caller credential to create the session under, and the credential
    /// whose <c>AppId</c> partitions the session cache. <c>null</c> resolves to the process-wide
    /// default credential (unchanged behavior for interactive/daemon callers, which never pass
    /// one).</param>
    public Task<SandboxSession> GetOrCreateSessionAsync(
        WorkspaceRef workspaceRef,
        CancellationToken ct = default,
        SandboxCredential? credential = null
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(workspaceRef);

        var workspaceId = string.IsNullOrWhiteSpace(workspaceRef.Id) ? DefaultWorkspaceId : workspaceRef.Id;
        var effectiveRef = workspaceRef with { Id = workspaceId };
        var effectiveCredential = credential ?? _defaultCredential;
        var key = (workspaceId, effectiveCredential.AppId, effectiveRef.ReadOnlyEgress, effectiveRef.OwnerThreadId);

        if (effectiveRef.OwnerThreadId is not { } owner)
        {
            return GetOrAddSlot(key, effectiveRef, effectiveCredential, ct) is { } slot
                ? AwaitAndEvictOnFailureAsync(key, slot)
                : Task.FromCanceled<SandboxSession>(ct);
        }

        // An owner's slot is looked up under the release lock, so an owner release's take-out falls wholly before
        // this lookup (and then its fence holds this create back) or wholly after it (and then it takes out what this
        // added). A release that moves the conversation holds the owner's next sandbox back until it is done, and a
        // ref captured before that move is re-resolved to the directory it committed: either way the sandbox is
        // created from the committed settings, whichever path asks (a fresh build, a refresh, a liveness recreate).
        Task? fence;
        Lazy<Task<SandboxSession>>? lazy = null;
        lock (_ownerReleaseLock)
        {
            if (!_ownerFences.TryGetValue(owner, out fence) || fence.IsCompleted)
            {
                fence = null;
                lazy = GetOrAddSlot(key, ResolveOwnerMove(effectiveRef), effectiveCredential, ct);
            }
        }

        return fence is not null ? GetOrCreateAfterOwnerFenceAsync(fence, workspaceRef, ct, credential)
            : lazy is not null ? AwaitAndEvictOnFailureAsync(key, lazy)
            : Task.FromCanceled<SandboxSession>(ct);
    }

    /// <summary>
    /// The slot for <paramref name="key"/>, adding a creation from <paramref name="workspaceRef"/> when empty, or
    /// <see langword="null"/> when it is empty and <paramref name="ct"/> is already cancelled.
    /// </summary>
    /// <remarks>
    /// A caller that has stopped waiting (a REST turn past its deadline) must not start a create nobody waits
    /// for, so an empty slot is left empty for it. A slot that exists is returned whatever the token says: its
    /// creation may be shared with other callers and is never cancelled or failed on one caller's behalf.
    /// </remarks>
    private Lazy<Task<SandboxSession>>? GetOrAddSlot(
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) key,
        WorkspaceRef workspaceRef,
        SandboxCredential credential,
        CancellationToken ct
    )
    {
        if (_sessions.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (ct.IsCancellationRequested)
        {
            return null;
        }

        // Use CancellationToken.None inside the single-flight Lazy factory: the shared creation task
        // must not be poisoned by the first caller's request-scoped token being cancelled (e.g. that
        // caller disconnecting), which would otherwise fail it for all concurrent waiters.
        // The creation starts on the thread pool, so the factory publishes its task at once: a create or
        // adoption that blocks on synchronous I/O (a store open) blocks no reader of the slot, such as a
        // conversation delete waiting for it, and each such reader awaits the one shared task.
        return _sessions.GetOrAdd(
            key,
            _ => new Lazy<Task<SandboxSession>>(
                () => Task.Run(() => CreateSessionAsync(workspaceRef, CancellationToken.None, credential)),
                LazyThreadSafetyMode.ExecutionAndPublication
            )
        );
    }

    /// <summary>
    /// Awaits the cached creation task. On failure the cached <see cref="Lazy{T}"/> is evicted so a
    /// later call retries instead of replaying the cached fault. On success this is also where a
    /// freshly committed session's <see cref="LifecycleEventTypes.SandboxCreated"/> event is
    /// published — see <see cref="_unreportedCreations"/> for why it happens here and not inside the
    /// creation itself.
    /// </summary>
    private async Task<SandboxSession> AwaitAndEvictOnFailureAsync(
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) key,
        Lazy<Task<SandboxSession>> lazy
    )
    {
        SandboxSession session;
        try
        {
            session = await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            // Only evict the entry we own, in case another creation has since replaced it.
            _ = (
                (ICollection<
                    KeyValuePair<
                        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId),
                        Lazy<Task<SandboxSession>>
                    >
                >)
                    _sessions
            ).Remove(
                new KeyValuePair<
                    (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId),
                    Lazy<Task<SandboxSession>>
                >(key, lazy)
            );
            throw;
        }

        // Outside the catch on purpose: the session is committed and healthy, and an observation
        // failure must never look like a creation failure and evict it.
        await PublishPendingCreationAsync(session).ConfigureAwait(false);
        return session;
    }

    /// <summary>
    /// Publishes the <see cref="LifecycleEventTypes.SandboxCreated"/> event for
    /// <paramref name="session"/> if this caller is the one that claims it, and does nothing at all
    /// otherwise — a cache hit, a second concurrent waiter, or a host that observes nothing.
    /// </summary>
    /// <remarks>
    /// No-throw by contract, including on cancellation. Session creation succeeded; a subscriber that
    /// could not be reached is a dropped event, which the sequence gap already makes visible, and is
    /// never a reason to fail the caller that now holds a perfectly good session.
    /// </remarks>
    private async Task PublishPendingCreationAsync(SandboxSession session)
    {
        if (!_lifecycle.PublishesEvents || !_unreportedCreations.TryRemove(session.SessionId, out var payload))
        {
            return;
        }

        try
        {
            var envelope = LifecycleSerializer.CreateEnvelope(
                LifecycleEventTypes.SandboxCreated,
                payload,
                LifecycleSourceStream.ForSandbox(session.SessionId),
                _lifecycle.SequenceAllocator,
                _lifecycle.TimeProvider.GetUtcNow(),
                new LifecycleCorrelation { SandboxSessionId = session.SessionId, WorkspaceId = session.WorkspaceId }
            );

            await _lifecycle.Publisher.PublishAsync(envelope).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Dropping lifecycle event {EventType} for sandbox session {SessionId}",
                LifecycleEventTypes.SandboxCreated,
                session.SessionId
            );
        }
    }

    /// <summary>
    /// Projects the SDK's confirmed-inventory read model onto the event payload's.
    /// </summary>
    /// <remarks>
    /// A straight field copy, deliberately. The SDK already applied the fail-closed rule — only a
    /// gateway that said <c>confirmed</c> yields items, and anything else arrives as unavailable with
    /// a reason and no items — so re-deriving it here would be a second place for the two answers to
    /// disagree. Identity and version are all that crosses: manifests, install paths, and publisher
    /// metadata are not on the SDK model and are not wanted on the event.
    /// </remarks>
    private static SandboxInventorySummary ToInventorySummary(SandboxInventory inventory) =>
        new()
        {
            Status = inventory.Status,
            UnavailableReason = inventory.UnavailableReason,
            Items =
            [
                .. inventory.Items.Select(item => new SandboxInventoryEntry
                {
                    Kind = item.Kind,
                    Id = item.Id,
                    Version = item.Version,
                }),
            ],
        };

    /// <summary>
    /// Like <see cref="GetOrCreateSessionAsync(string, CancellationToken, SandboxCredential?)"/>,
    /// but additionally verifies the cached session still exists on the gateway and transparently
    /// recreates it when it does not. See the <see cref="WorkspaceRef"/> overload for the full
    /// rationale.
    /// </summary>
    /// <param name="workspaceId">Logical workspace key.</param>
    /// <param name="ct">Cancellation token observed by the call.</param>
    /// <param name="credential">Caller credential; see the <see cref="WorkspaceRef"/> overload.</param>
    public Task<SandboxSession> GetOrCreateLiveSessionAsync(
        string workspaceId = DefaultWorkspaceId,
        CancellationToken ct = default,
        SandboxCredential? credential = null
    )
    {
        return GetOrCreateLiveSessionAsync(new WorkspaceRef(workspaceId), ct, credential);
    }

    /// <summary>
    /// Returns a sandbox session for <paramref name="workspaceRef"/> that is guaranteed to still be
    /// known to the gateway. The in-memory cache (<see cref="GetOrCreateSessionAsync(WorkspaceRef, CancellationToken, SandboxCredential?)"/>)
    /// is reused as-is while the session is healthy, but the gateway evicts idle sessions on its own
    /// schedule — after which every call for that id returns <c>404 "Session not found"</c>. Reusing
    /// the dead handle silently strips the session's marketplace-provided tools (e.g.
    /// <c>sandbox-Skill</c>). On a definitive 404 this method drops the stale cache entry and
    /// recreates the session with the same workspace + marketplace selection, so callers always get a
    /// live session with the full tool set. Non-404 probe failures are treated as "still ours" to
    /// avoid churning a healthy session when the gateway is briefly unreachable.
    /// </summary>
    /// <param name="workspaceRef">The workspace identity + directory to mount.</param>
    /// <param name="ct">Cancellation token observed by the call.</param>
    /// <param name="credential">Caller credential to (re)create the session under; <c>null</c>
    /// resolves to the process-wide default. Passing the SAME credential on every call for a given
    /// conversation (the caller's responsibility — see <c>MultiTurnAgentPool</c>'s frozen
    /// <c>CallerCredential</c>) is what makes a background recreate after eviction reuse the
    /// original creator's identity instead of silently falling back to the default.</param>
    public async Task<SandboxSession> GetOrCreateLiveSessionAsync(
        WorkspaceRef workspaceRef,
        CancellationToken ct = default,
        SandboxCredential? credential = null
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(workspaceRef);

        var workspaceId = string.IsNullOrWhiteSpace(workspaceRef.Id) ? DefaultWorkspaceId : workspaceRef.Id;
        var effectiveRef = workspaceRef with { Id = workspaceId };
        var effectiveCredential = credential ?? _defaultCredential;

        var session = await GetOrCreateSessionAsync(effectiveRef, ct, effectiveCredential).ConfigureAwait(false);

        // Short-circuit deliberately BEFORE the probe, not inside it: the point of the freshness window
        // is that back-to-back turns cost no gateway round-trip at all (#93). Everything past this point
        // — including what a failed probe does — is unchanged, because the window only ever suppresses a
        // probe whose answer is already known, never one that could have said "evicted".
        if (
            IsRecentlyVerified(session.SessionId)
            || await IsSessionAliveAsync(session.SessionId, ct).ConfigureAwait(false)
        )
        {
            return session;
        }

        _logger.LogWarning(
            "Sandbox gateway no longer recognizes session {SessionId} for workspace {WorkspaceId} "
                + "(likely evicted after idle); recreating it so marketplace tools are restored.",
            session.SessionId,
            workspaceId
        );

        // Re-read current workspace configuration BEFORE invalidating anything. `effectiveRef` is
        // whatever the caller captured when its agent was built, which may be minutes or hours stale:
        // recreating from it would silently restore the marketplace/plugin selection as it stood back
        // then and make the user's later edit look like it was thrown away. No hook, a workspace that
        // has since been deleted (null), or a store that FAILS all fall back to the captured ref —
        // recoverable beats empty. Scoped deliberately to this recreate path: the healthy-session fast
        // path above returns without ever touching the store.
        //
        // THE ORDER IS LOAD-BEARING; do not tidy this back below the invalidate. The reload is I/O —
        // a file read plus a parse of the whole workspace catalog — and any I/O between the removal of
        // the cache entry and the recreate is a window in which a concurrent caller can publish its
        // own session into the empty (workspaceId, appId) slot. The recreate below then resolves that
        // caller's session instead of building one from what was just reloaded, so the freshly read
        // configuration is discarded and the user's edit is lost exactly as if it had never happened.
        // Reading first means there is nothing left to lose by the time the slot is vacated.
        //
        // This NARROWS the window; it does not close it. What remains is the removal itself plus the
        // secret-store delete inside InvalidateSessionAsync, and a creation landing in there still
        // wins the slot and still carries a stale ref. Closing it needs a workspace-scoped admission
        // gate, which is tracked separately — see issue #288.
        WorkspaceRef? reloaded = null;
        if (_reloadWorkspaceRef is not null)
        {
            try
            {
                reloaded = await _reloadWorkspaceRef(workspaceId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Nothing has been torn down yet, so a reload failure costs the caller nothing: the
                // live session is untouched and the recreate below simply proceeds from the captured
                // ref, which is the same fallback a missing hook or a deleted workspace takes. The
                // store reads a file (corrupt JSON, a concurrent atomic-replace) so throwing is a
                // real, reachable state, not a theoretical one.
                // A cancellation is NOT swallowed: it means this work was abandoned, so pressing on
                // would create a gateway session nobody is waiting for. Because this now runs before
                // the invalidate, that propagation also leaves the existing session in place rather
                // than abandoning the caller mid-teardown with its session already evicted.
                _logger.LogWarning(
                    ex,
                    "Failed to reload workspace {WorkspaceId} while recreating an evicted session; "
                        + "recreating from the captured ref instead.",
                    workspaceId
                );
            }
        }

        await InvalidateSessionAsync(
                (workspaceId, effectiveCredential.AppId, effectiveRef.ReadOnlyEgress, effectiveRef.OwnerThreadId),
                session
            )
            .ConfigureAwait(false);

        // Pin the id: the recreate must land on the SAME (workspaceId, appId) partition that was just
        // invalidated, whatever id the store happens to echo back. Pin the read-only bit too: the reload
        // hook rebuilds the ref from the workspace catalog, which does not carry it, so an unpinned
        // recreate of a read-only session would ask for a full-write sandbox.
        // A dedicated sandbox's owner and working directory are conversation settings the catalog does not carry
        // either, so they are pinned the same way: unpinned, the recreate would land in the shared sandbox, writable
        // everywhere.
        var refreshedRef = reloaded is null
            ? effectiveRef
            : reloaded with
            {
                Id = workspaceId,
                ReadOnlyEgress = effectiveRef.ReadOnlyEgress,
                OwnerThreadId = effectiveRef.OwnerThreadId,
                WorkingDir = effectiveRef.OwnerThreadId is null ? reloaded.WorkingDir : effectiveRef.WorkingDir,
            };

        return await GetOrCreateSessionAsync(refreshedRef, ct, effectiveCredential).ConfigureAwait(false);
    }

    /// <summary>
    /// Probes the gateway for <paramref name="sessionId"/>. Returns <c>false</c> only on a definitive
    /// <c>404</c> (the gateway has forgotten the session); any other status — success OR a transient
    /// error — is reported as alive so a flaky gateway never triggers needless recreation.
    /// </summary>
    private async Task<bool> IsSessionAliveAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        // Cap the probe well under the shared client timeout: a wedged (non-404) gateway must not
        // stall the turn — degrade quickly to "assume alive" instead. The linked token still honours
        // a genuine caller cancellation.
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(SessionLivenessProbeTimeout);
        try
        {
            _ = await ClientFor(CredentialFor(sessionId)).GetAsync(sessionId, probeCts.Token).ConfigureAwait(false);
            // The gateway just confirmed this session, so the next acquisitions within the freshness
            // window can skip the round-trip. Only this branch stamps: the catch-all below reports
            // "alive" without having heard from the gateway at all.
            MarkSessionVerified(sessionId);
            return true;
        }
        catch (SandboxException ex) when (ex.Kind == SandboxErrorKind.NotFound)
        {
            // Auth-scoping signal: a KNOWN session id (we hold a handle to it) 404ing while valid
            // auth headers were sent may indicate the session belongs to a different app id rather
            // than being genuinely evicted. Does not change control flow — the caller still treats
            // this as "not alive" and recreates.
            _logger.LogWarning(
                "Sandbox gateway returned 404 for known session {SessionId} with auth headers "
                    + "present ({is_scoped_404}); may indicate app-id scoping/ownership drift "
                    + "rather than a genuinely evicted session.",
                sessionId,
                true
            );
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // genuine caller cancellation — propagate
        }
        catch (Exception ex)
        {
            // Probe timeout or transient error — including a malformed/empty 2xx body, which the SDK
            // surfaces as Protocol — → assume alive so a flaky/slow gateway never churns a healthy
            // session (recreating wouldn't help if the gateway is unreachable anyway). Only a
            // definitive 404 (handled above) reports "not alive", matching the pre-SDK contract.
            _logger.LogInformation(
                ex,
                "Liveness probe for sandbox session {SessionId} failed or timed out; assuming the session is still alive.",
                sessionId
            );
            return true;
        }
    }

    /// <summary>
    /// True when <paramref name="sessionId"/> was confirmed alive by the gateway less than
    /// <see cref="SessionLivenessFreshness"/> ago, so the acquisition can skip its liveness probe (#93).
    /// </summary>
    /// <remarks>
    /// Unknown sessions and non-positive ages both report stale, so the probe still runs. The latter
    /// matters because the stamp is a wall-clock reading: were the clock to step backwards, treating a
    /// negative age as "very fresh" would suppress probes until it caught up again.
    /// </remarks>
    private bool IsRecentlyVerified(string sessionId)
    {
        if (!_sessionVerifiedAtUtcTicks.TryGetValue(sessionId, out var verifiedAtUtcTicks))
        {
            return false;
        }

        var age = _timeProvider.GetUtcNow() - new DateTimeOffset(verifiedAtUtcTicks, TimeSpan.Zero);
        return age >= TimeSpan.Zero && age < SessionLivenessFreshness;
    }

    /// <summary>
    /// Records that the gateway confirmed <paramref name="sessionId"/> just now, opening a fresh
    /// <see cref="SessionLivenessFreshness"/> window.
    /// </summary>
    private void MarkSessionVerified(string sessionId) =>
        _sessionVerifiedAtUtcTicks[sessionId] = _timeProvider.GetUtcNow().UtcTicks;

    /// <summary>
    /// Drops a dead session from both caches so the next request recreates it. Removes the
    /// per-(workspace id, caller app id) creation entry, then funnels through
    /// <see cref="EvictSessionStateAsync"/> so EVERY per-session collection is cleared — not just the
    /// main maps. The gateway already dropped this session (a 404 liveness probe is what brought us
    /// here), so no DELETE is issued.
    /// </summary>
    private async Task InvalidateSessionAsync(
        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) key,
        SandboxSession session
    )
    {
        // Remove the cached creation ONLY when it still holds the exact dead session — mirroring
        // AwaitAndEvictOnFailureAsync's "only evict the entry we own" discipline. A plain key-removal
        // would clobber a fresh session a concurrent caller may have just installed, orphaning it on
        // the gateway and causing churn.
        if (
            _sessions.TryGetValue(key, out var lazy)
            && lazy.IsValueCreated
            && lazy.Value.IsCompletedSuccessfully
            && ReferenceEquals(lazy.Value.Result, session)
        )
        {
            _ = (
                (ICollection<
                    KeyValuePair<
                        (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId),
                        Lazy<Task<SandboxSession>>
                    >
                >)
                    _sessions
            ).Remove(
                new KeyValuePair<
                    (string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId),
                    Lazy<Task<SandboxSession>>
                >(key, lazy)
            );

            // Only when this call actually freed the slot: the next create for it is this session's
            // successor, and its event says so. Recording it when a concurrent caller had already
            // replaced the entry would attribute the replacement to a session that was never removed.
            if (_lifecycle.PublishesEvents)
            {
                _replacedSessions[key] = session.SessionId;
            }
        }

        // Clear every per-session-id-indexed collection so a gateway-evicted session leaves no stale
        // sub-agent binding / thread routing / discovery-ledger state behind until registry disposal.
        await EvictSessionStateAsync(session).ConfigureAwait(false);
    }

    /// <summary>
    /// Evicts EVERY per-session-id-indexed collection for <paramref name="session"/>: the reverse
    /// session map, sub-agent bindings, thread routing, discovery dedup ledger, the liveness freshness
    /// stamp, the creating credential
    /// (releasing its per-credential client refcount), and the persisted webhook secret. Both the
    /// liveness-eviction path (<see cref="InvalidateSessionAsync"/>) and the explicit-teardown path
    /// (<see cref="DestroyWorkspaceSessionsCoreAsync"/>) funnel through here so a new per-session collection
    /// can never be wired into one lifecycle path and silently forgotten by the other. Deliberately does
    /// NOT touch the <see cref="_sessions"/> creation slot (its removal differs per caller) and does NOT
    /// issue the gateway DELETE — only <see cref="DestroyWorkspaceSessionsCoreAsync"/> does that, and it calls
    /// this AFTER the DELETE so the session's creating credential is still resolvable for it.
    /// </summary>
    /// <remarks>
    /// <see cref="_unreportedCreations"/> is the one per-session-id collection deliberately left alone.
    /// It holds a fact that already happened — this session WAS created — and the caller that is
    /// awaiting the creation drains it moments later regardless of what happens here. Evicting it would
    /// be the only way to lose a true event, and it cannot leak: every stashed entry has a caller that
    /// drains it by construction — <see cref="AwaitAndEvictOnFailureAsync"/> for a cached resolve, and
    /// <see cref="CreatePluginSelectionCandidateAsync"/> for a plugin-selection candidate, which has no
    /// cache slot and so cannot go through the former. Any future create path that bypasses both MUST
    /// call <see cref="PublishPendingCreationAsync"/> itself.
    /// <para>
    /// <paramref name="retire"/> evicts a session that still exists on the gateway (an owner release that retires it):
    /// its webhook secret stays for a command it still runs, and so does its owner's record of it. Otherwise the
    /// session is gone, and an owned one is dropped from its owner's records too. Its webhook secret is removed
    /// as well unless <paramref name="removeSecret"/> is <see langword="false"/>: the caller then removes it itself
    /// (<see cref="RemoveSessionSecretAsync"/>) once this completes.
    /// </para>
    /// </remarks>
    private async Task EvictSessionStateAsync(SandboxSession session, bool retire = false, bool removeSecret = true)
    {
        // Reverse map removal is exact: only drops the entry when it still points at this session, so a
        // concurrent recreation's mapping is never clobbered.
        _ = ((ICollection<KeyValuePair<string, SandboxSession>>)_sessionsById).Remove(
            new KeyValuePair<string, SandboxSession>(session.SessionId, session)
        );
        _ = _subAgentBindings.TryRemove(session.SessionId, out _);
        _ = _sessionThreads.TryRemove(session.SessionId, out _);
        _ = _discoverySeen.TryRemove(session.SessionId, out _);
        _ = _webhookEventsSeen.TryRemove(session.SessionId, out _);
        _ = _sessionMcpContexts.TryRemove(session.SessionId, out _);
        _ = _backgroundTaskOwners.TryRemove(session.SessionId, out _);
        // Unreachable rather than wrong once the session is gone - ids are gateway-allocated and never
        // reissued, so nothing can consult this entry again. It is removed because the funnel contract
        // above requires it: a per-session-id map left growing across a long-lived process is a leak.
        _ = _sessionVerifiedAtUtcTicks.TryRemove(session.SessionId, out _);
        // Drop the session's credential and release its client refcount (evicting+disposing the per-
        // credential client when this was its last session). Guarded on the TryRemove so an already-
        // invalidated session never double-decrements.
        if (_sessionCredentials.TryRemove(session.SessionId, out var credential))
        {
            DecrementSessionRefAndMaybeDispose(credential);
        }
        ForgetSessionEnvState(session.SessionId);
        if (retire)
        {
            return;
        }

        await ForgetOwnedRecordAsync(session).ConfigureAwait(false);
        if (removeSecret)
        {
            await RemoveSessionSecretAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes the persisted webhook secret of <paramref name="session"/>, which the gateway no longer has. Call only
    /// once its in-memory eviction (<see cref="EvictSessionStateAsync"/>) is done.
    /// </summary>
    private async Task RemoveSessionSecretAsync(SandboxSession session)
    {
        // The in-memory eviction is COMMITTED: the session is now unreachable through every
        // per-session collection. The persisted webhook secret is the last authenticator that could
        // still validate a callback for this dead session, so its removal MUST run to completion under
        // CancellationToken.None — never the caller's cancellable token. Cancelling between the
        // committed in-memory eviction and the file delete would otherwise leave a valid on-disk secret
        // for a session the registry already considers gone, letting a later callback authenticate a
        // supposedly dead session. Best-effort: a filesystem failure is logged and swallowed so it
        // can't leave the rest of teardown half-done.
        try
        {
            await _sessionSecretStore.RemoveAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to remove webhook secret for evicted session {SessionId}; continuing teardown.",
                session.SessionId
            );
        }
    }

    /// <summary>
    /// POSTs a sandbox-create request to the gateway and maps the response to a
    /// <see cref="SandboxSession"/>.
    /// </summary>
    /// <param name="workspaceRef">The workspace identity + directory to mount.</param>
    /// <param name="ct">Cancellation token observed by the call.</param>
    /// <param name="credential">Caller credential to create the session under; <c>null</c> resolves
    /// to the process-wide default (M1 behavior, still the only path for the daemon and every
    /// contextless caller).</param>
    /// <param name="pluginCandidate">A plugin-selection candidate, created beside the session it may replace: never an
    /// adopted one (that would carry the old plugins), and recorded without retiring the one still serving.</param>
    private async Task<SandboxSession> CreateSessionAsync(
        WorkspaceRef workspaceRef,
        CancellationToken ct,
        SandboxCredential? credential = null,
        bool pluginCandidate = false
    )
    {
        var workspaceId = workspaceRef.Id;

        // Surface the clear, actionable gateway error here (not at app startup) — this is the
        // first point at which Workspace Agent mode actually requires a healthy gateway. Wrap the
        // gateway-unreachable failure as SandboxSessionUnavailableException so the WebSocket layer
        // surfaces a clean client error instead of crashing the connection with an unhandled 500.
        try
        {
            await _gateway.EnsureReadyAsync(ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not SandboxSessionUnavailableException)
        {
            throw new SandboxSessionUnavailableException(workspaceId, statusCode: null, ex.Message, ex);
        }

        // Resolve only the workspace LEAF — the identifier sent to the gateway as the `workspace`
        // field. The client deliberately does NOT touch the workspace filesystem here: the sandbox
        // gateway may be on a remote machine, and it owns workspace directory creation
        // (create-if-missing) and mounting. A local WorkspaceBasePath/WorkspacePath is used only by
        // the spawn path to provision a LOCAL gateway (SandboxGatewayLifetime.EnsureWorkspaceDirectory)
        // — it is neither required nor resolved to a local path when adopting a (possibly remote) gateway.
        var (_, workspaceLeaf, _) = _options.ResolveWorkspace(workspaceRef.DirectoryRelPath);
        var workspaceRelPath = workspaceLeaf ?? string.Empty;

        // SECRET — never log. Generated fresh per session so a restart never invalidates a live
        // session's webhook auth (the secret is persisted to disk below once the session id is
        // known) and so two sessions' secrets can never be cross-validated against each other.
        var sessionSecret = RandomNumberGenerator.GetHexString(64);
        var effectiveCredential = credential ?? _defaultCredential;
        var mcpContext = SandboxMcpConfiguration.Snapshot(_options.Mcp, effectiveCredential.AppId);
        if (
            mcpContext is not null
            && (mcpContext.Policy.Egress == SandboxMcpEgress.Auto || mcpContext.Bindings.Count > 0)
            && (!_authOptions.Webhook.UseSandboxWebhook || !DiscoveryEnabled)
        )
        {
            throw new ArgumentException("MCP automatic setup requires an enabled unified sandbox webhook.");
        }
        var (authProviders, network) = BuildAuthProviders(sessionSecret, mcpContext, workspaceRef.ReadOnlyEgress);
        var (discovery, webhook) = BuildEventDelivery(sessionSecret, mcpContext is not null);
        // Per-workspace marketplace selection wins; fall back to the global config default when the
        // workspace enables none. Either way `null` means "omit the field, gateway picks its default".
        // Shared with the workspace plugin-selection validator so a selection can never be rejected
        // against a different set than the session it gates is about to be created with.
        var marketplaces = MarketplaceAliases.ResolveEffective(workspaceRef.Marketplaces, _options.Marketplaces);
        // The effective credential for this creation: caller-supplied (M2 per-caller passthrough) or
        // the process-wide default (M1 behavior, still the only path for the daemon and any other
        // contextless caller).
        // The SDK owns protocol only: it maps this fully-formed request to the wire
        // `app.id` (from the credential-scoped client) / `workspace` / `auth_providers` / `network` /
        // `discovery` / `marketplaces` shape the gateway expects — identical bytes to the hand-rolled
        // DTOs this migration removed.
        var createRequest = new SandboxCreateRequest(
            workspaceRelPath,
            marketplaces,
            authProviders,
            network,
            discovery,
            // Tri-state passthrough — NOT `?? []`. Null must stay null so the field is omitted and the
            // gateway applies its legacy "all plugins" default; an empty list is a deliberate
            // "load none" that has to reach the wire as an explicit empty array.
            workspaceRef.PluginSelection,
            workspaceRef.Env,
            pluginMounts:
            [
                .. _options.PluginMounts.Select(mount => new SandboxPluginMount(mount.Path, mount.Name, mount.Origin)),
            ],
            image: workspaceRef.Image,
            workingDir: workspaceRef.WorkingDir,
            webhook: webhook
        )
        {
            Mcp = mcpContext?.Policy,
        };

        if (createRequest.Env.Count > 0)
        {
            // Keys only — never values, which may carry secrets.
            _logger.LogInformation(
                "Sandbox session env: {KeyCount} key(s): {Keys}",
                createRequest.Env.Count,
                string.Join(", ", createRequest.Env.Keys)
            );
        }

        _logger.LogInformation(
            "Sandbox session marketplace selection: {Marketplaces}",
            marketplaces is { Count: > 0 } ? string.Join(", ", marketplaces) : "(gateway default)"
        );

        _logger.LogInformation(
            "Creating sandbox session for workspace {WorkspaceId} (app {AppId}, path '{WorkspaceRelPath}')",
            workspaceId,
            effectiveCredential.AppId,
            workspaceRelPath
        );

        if (authProviders is { Count: > 0 })
        {
            // Log only which providers were attached — never the shared secret.
            _logger.LogInformation(
                "Sandbox session created with auth providers: {Providers}",
                string.Join(", ", authProviders.Select(p => p.Id))
            );
        }

        if (workspaceRef.ReadOnlyEgress)
        {
            // Rule ids and methods only: the evidence that this create asked for read-only ADO and GitHub egress.
            _logger.LogInformation(
                "Creating read-only-egress sandbox session for workspace {WorkspaceId} (app {AppId}); rules: {Rules}",
                workspaceId,
                effectiveCredential.AppId,
                string.Join(
                    ", ",
                    (network ?? []).Select(rule =>
                        $"{rule.Id}[{(rule.Methods.Count == 0 ? "*" : string.Join("/", rule.Methods))}]"
                    )
                )
            );
        }

        // Reserve the per-credential client's session refcount BEFORE using it for the create, so a
        // concurrent last-session destroy under the SAME credential cannot decrement to zero and dispose
        // the transport while this create is still in flight (two workspaces under one credential — the
        // daemon's normal multi-workspace case). The reservation IS this session's refcount on success; on
        // ANY failure the finally below rolls it back (evicting+disposing the client if it was the last).
        var client = AcquireClientForSession(effectiveCredential);
        var reservationCommitted = false;
        try
        {
            // A conversation's own sandbox from before a restart is reused while the gateway still has it, so the
            // restart creates nothing and the old one is not left to sleep untracked.
            if (
                !pluginCandidate
                && await TryAdoptOwnedSessionAsync(
                        workspaceRef,
                        workspaceRelPath,
                        effectiveCredential,
                        client,
                        mcpContext,
                        ct
                    )
                    .ConfigureAwait(false)
                    is { } adopted
            )
            {
                reservationCommitted = true;
                return adopted;
            }

            SandboxInfo info;
            try
            {
                if (_options.OfferSearchTools)
                {
                    Version? gatewayVersion = null;
                    try
                    {
                        gatewayVersion = await client.GetGatewayVersionAsync(ct).ConfigureAwait(false);
                    }
                    catch (SandboxException ex) when (!ct.IsCancellationRequested)
                    {
                        // The version only decides whether to ask for the search tools, and a GET that timed out does
                        // not prove the POST would. A gateway that is really down fails the create below, which reports
                        // it with the right error, so a stalled gateway can cost two budgets here: the probe's, then
                        // the create's own fresh one.
                        _logger.LogWarning(
                            ex,
                            "Sandbox gateway version probe failed for workspace {WorkspaceId}",
                            workspaceId
                        );
                    }

                    if (SandboxClient.SupportsSearchTools(gatewayVersion))
                    {
                        createRequest = createRequest.WithSkills(
                            new SandboxSkillsPolicy(searchTool: true, agentsSearchTool: false)
                        );
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Sandbox gateway version {GatewayVersion} is older than {MinimumVersion} or unknown: "
                                + "the create for workspace {WorkspaceId} omits the search-tool request flags",
                            gatewayVersion,
                            SandboxClient.SearchToolsMinimumVersion,
                            workspaceId
                        );
                    }
                }

                info = await client.CreateAsync(createRequest, ct).ConfigureAwait(false);
            }
            catch (SandboxException ex) when (ex.Kind == SandboxErrorKind.TransportTimeout)
            {
                // The gateway was unreachable (down / restarting / connection refused) or the request
                // timed out. Surface it as the same clean, handled "sandbox unavailable" signal the
                // WebSocket and mode-switch layers already catch — not a raw exception that crashes the
                // request with an unhandled 500. (A genuine CALLER cancellation is re-thrown by the SDK as
                // OperationCanceledException, not a SandboxException, so it bypasses this catch.)
                _logger.LogWarning(
                    ex,
                    "Sandbox create could not reach the gateway at {GatewayBaseUrl} for workspace {WorkspaceId}",
                    _gateway.GatewayBaseUrl,
                    workspaceId
                );
                throw new SandboxSessionUnavailableException(
                    workspaceId,
                    statusCode: null,
                    $"Could not reach the sandbox gateway at {_gateway.GatewayBaseUrl} to create a session "
                        + $"for workspace '{workspaceId}'.",
                    ex
                );
            }
            catch (SandboxException ex) when (ex.Kind == SandboxErrorKind.Authorization)
            {
                // Distinct marker from the connectivity-failure path above: this is the gateway actively
                // rejecting the presented credential (misconfigured/rotated/wrong app key), not an
                // unreachable gateway. The SDK never reads the gateway auth-rejection body (the response
                // most likely to echo submitted credential material), so only the app id + status code are
                // logged — preserving the never-log-the-key invariant.
                _logger.LogError(
                    "Sandbox create failed for workspace {WorkspaceId}: sandbox_auth_failed "
                        + "({StatusCode}) for app {AppId}",
                    workspaceId,
                    ex.StatusCode,
                    effectiveCredential.AppId
                );
                throw new SandboxSessionUnavailableException(
                    workspaceId,
                    ex.StatusCode,
                    // Client-safe: names only the app id + status code, never any upstream auth output,
                    // so the controller-surfaced `detail` field can never echo secret-bearing material.
                    $"sandbox_auth_failed: sandbox gateway rejected the credential for app "
                        + $"'{effectiveCredential.AppId}' creating a session for workspace '{workspaceId}' "
                        + $"({ex.StatusCode})."
                );
            }
            catch (SandboxException ex) when (ex.StatusCode is >= 200 and < 300)
            {
                // A success status with an unusable body (missing session id or malformed JSON), which the
                // SDK classifies as Protocol. Mirrors the pre-SDK "success but no session id"
                // InvalidOperationException.
                // The SDK message is carried because it is the only place that says WHICH part was unusable
                // (no session id, or a home the gateway did not acknowledge — a sandbox it already deleted).
                throw new InvalidOperationException(
                    $"Sandbox gateway returned a success status but an unusable response for workspace "
                        + $"'{workspaceId}': {ex.Message}",
                    ex
                );
            }
            catch (SandboxException ex)
            {
                // Any other non-success status (e.g. a rejected network policy 4xx/5xx). The SDK never
                // surfaces the gateway body, so the previous body-in-log/message diagnostic is dropped in
                // favour of the status code; the observable outcome (SandboxSessionUnavailableException
                // carrying the gateway status) is unchanged.
                // The gateway's machine-readable error_code (e.g. image_not_allowed) names the reason without
                // echoing the free-text body, so it is safe to log and to surface.
                _logger.LogError(
                    "Sandbox create failed for workspace {WorkspaceId}: {StatusCode} {ErrorCode}",
                    workspaceId,
                    ex.StatusCode,
                    ex.ErrorCode
                );
                throw new SandboxSessionUnavailableException(
                    workspaceId,
                    ex.StatusCode,
                    $"Sandbox gateway returned {ex.StatusCode}"
                        + (ex.ErrorCode is { } errorCode ? $" ({errorCode})" : string.Empty)
                        + $" creating a session for workspace '{workspaceId}'."
                );
            }

            var hostPath = StripLongPathPrefix(info.WorkspaceContainerPath ?? string.Empty);
            // Carry the gateway's OWN resolution (not an echo of what was requested): it may have
            // dropped ids or reported that it cannot filter at all, and callers above need to see
            // what actually loaded. Null when the gateway reported no block.
            var session = new SandboxSession(
                workspaceId,
                info.SessionId,
                workspaceRelPath,
                hostPath,
                info.PluginResolution,
                // The EFFECTIVE list resolved above, so a replacement session can be created with the
                // same marketplace scope without re-reading the global default.
                marketplaces,
                info.Image,
                info.ImageDigest,
                info.ImageReport,
                info.WorkspaceWorkingDir,
                // The same value that built this create's network rules above, so the factory's
                // session/thread check compares against what the gateway was actually sent.
                workspaceRef.ReadOnlyEgress,
                workspaceRef.OwnerThreadId
            );

            // The gateway session now exists remotely. Publish its maps and persist its secret as one
            // unit: if ANY step fails (e.g. SaveAsync throws or is cancelled), the remote session and
            // these map entries would otherwise be orphaned while the faulting Lazy<> single-flight
            // retries into a SECOND gateway session — with discovery/liveness seeing stale state in
            // between. So roll back exactly the entries this attempt added and best-effort destroy the
            // just-created remote session before letting the exception propagate.
            try
            {
                // Register the reverse session-id → session mapping so the context-discovery webhook can
                // resolve back to the session. Last-write-wins is acceptable because session ids are
                // gateway-allocated and unique per creation.
                _sessionsById[session.SessionId] = session;
                // Capture the credential this session was created with so contextless paths (liveness,
                // destroy, discovery) resolve the SAME credential via CredentialFor, not the process
                // default (relevant once M2 lets callers create under a per-caller credential).
                _sessionCredentials[session.SessionId] = effectiveCredential;
                if (mcpContext is not null)
                {
                    _sessionMcpContexts[session.SessionId] = mcpContext;
                }
                // Seed the env-state cache with exactly what was just sent on create, so the first
                // EnsureSessionEnvAsync call for this session diffs against reality instead of issuing a
                // redundant GET.
                SeedSessionEnvState(session.SessionId, createRequest.Env);
                // Deliberately NOT stamped as verified here (#93). A successful create says the gateway
                // minted the session; it does not say a GET for that id under this credential will find
                // it — the scoping/ownership drift the probe's 404 branch logs is exactly a case where
                // those two answers differ. So the first acquisition still probes, and only the probe's
                // own confirmation opens a freshness window.
                // Test-only: lets a test land a cancellation in the create→persist window, which is
                // otherwise unreachable from outside. No-op (one null check) in production.
                if (AfterGatewayCreateBeforeSecretPersistForTest is { } afterCreateHook)
                {
                    await afterCreateHook(session).ConfigureAwait(false);
                }
                // Persist BEFORE returning: a webhook call for this session id must never race ahead of
                // its secret hitting disk. On failure the catch below tears the half-built session down
                // rather than leaving a session whose webhooks can never authenticate.
                await _sessionSecretStore.SaveAsync(session.SessionId, sessionSecret, ct).ConfigureAwait(false);
                // Recorded before returning for the same reason: a sandbox its owner does not record would outlive a
                // restart unreachable, and its conversation's delete would never reach it.
                await RecordOwnedSessionAsync(
                        session,
                        effectiveCredential,
                        workspaceRef.WorkingDir,
                        retireSameSlot: !pluginCandidate,
                        ct
                    )
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort destroy FIRST — DestroySessionAsync resolves the session's creating
                // credential via _sessionCredentials, so the DELETE must carry the owner's app id while
                // that entry is still present (a default/foreign id is rejected 404, leaking the remote
                // session). Uses CancellationToken.None so a cancelled create still attempts teardown.
                _ = await DestroySessionAsync(session, CancellationToken.None).ConfigureAwait(false);
                // Remove ONLY the entries this attempt added, and only while they still point at THIS
                // session, so a concurrent recreation is never clobbered (mirrors InvalidateSessionAsync).
                _ = ((ICollection<KeyValuePair<string, SandboxSession>>)_sessionsById).Remove(
                    new KeyValuePair<string, SandboxSession>(session.SessionId, session)
                );
                _ = ((ICollection<KeyValuePair<string, SandboxCredential>>)_sessionCredentials).Remove(
                    new KeyValuePair<string, SandboxCredential>(session.SessionId, effectiveCredential)
                );
                ForgetSessionEnvState(session.SessionId);
                _ = _sessionMcpContexts.TryRemove(session.SessionId, out _);
                // The secret may already be on disk (a failed owner record comes after it). No-op when it is not. A
                // failure here is logged, so the create's own failure is what propagates.
                try
                {
                    await _sessionSecretStore
                        .RemoveAsync(session.SessionId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception removeFailure)
                {
                    _logger.LogWarning(
                        removeFailure,
                        "Failed to remove webhook secret for rolled-back session {SessionId}",
                        session.SessionId
                    );
                }

                throw;
            }
            // The reservation acquired above IS this session's refcount — commit it (no extra increment),
            // so the finally does not roll it back.
            reservationCommitted = true;

            // Past the commit boundary: the gateway session exists, its maps are published, its secret
            // is on disk, and nothing after this point can roll it back. Only now is there a created
            // session to report. The event itself is left for the awaiting caller to publish so a
            // subscriber's latency never lands inside this shared creation — see _unreportedCreations.
            if (_lifecycle.PublishesEvents)
            {
                _ = _replacedSessions.TryRemove(
                    (workspaceId, effectiveCredential.AppId, workspaceRef.ReadOnlyEgress, workspaceRef.OwnerThreadId),
                    out var replacedSessionId
                );
                _unreportedCreations[session.SessionId] = new SandboxCreatedPayload
                {
                    SessionId = session.SessionId,
                    WorkspaceId = workspaceId,
                    WasRecreated = replacedSessionId is not null,
                    ReplacedSessionId = replacedSessionId,
                    Status = info.Status,
                    Inventory = ToInventorySummary(info.Inventory),
                };
            }

            if (webhook is not null && info.Webhook is null)
            {
                await WarnIfWebhookNotRegisteredAsync(client, session.SessionId, workspaceId, ct).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Created sandbox session {SessionId} for workspace {WorkspaceId} at host path {HostPath}",
                session.SessionId,
                workspaceId,
                session.HostPath
            );

            return session;
        }
        finally
        {
            if (!reservationCommitted)
            {
                // Create failed (or was cancelled) — release the reservation, evicting+disposing the client
                // if this was its last hold. A successful create keeps the reservation as the session's ref.
                DecrementSessionRefAndMaybeDispose(effectiveCredential);
            }
        }
    }

    /// <summary>
    /// Destroys every session cached for <paramref name="workspaceId"/> — across ALL caller app ids,
    /// since the cache is now partitioned by (workspace id, app id) (M2): a workspace id alone no
    /// longer identifies a single cache entry. Callers that only know the workspace id (e.g. the
    /// review daemon's per-run cleanup) still get complete teardown this way, rather than leaking
    /// every non-default-credential session forever. Evicts each entry's creation slot + reverse
    /// maps, then issues the gateway DELETE. Idempotent — a no-op when nothing is cached for the id.
    /// Released dedicated sandboxes still retiring on the workspace (an owner release the gateway
    /// refused) are deleted too, but each is evicted only once the gateway confirms it gone (a 404
    /// counts): one whose DELETE is refused or fails stays tracked, so the owner's next release, a
    /// workspace release retries it. Best-effort: gateway failures are logged and
    /// swallowed so run teardown never throws on a failed DELETE; a caller's cancellation still
    /// propagates. Cancellation is observed only BEFORE each entry is
    /// removed from the cache (the point of no return); once an entry is committed to teardown its
    /// remote DELETE + secret removal run under <see cref="CancellationToken.None"/> so a cancellation
    /// can never orphan the remote session or its persisted secret. A creation still in flight is awaited
    /// and then destroyed, never skipped: skipped, it would finish into a removed slot and live on untracked.
    /// </summary>
    public Task DestroyWorkspaceSessionAsync(string workspaceId, CancellationToken ct = default) =>
        DestroyWorkspaceSessionsCoreAsync(workspaceId, appId: null, ct);

    /// <summary>
    /// As <see cref="DestroyWorkspaceSessionAsync(string, CancellationToken)"/>, but only for the sessions created
    /// under <paramref name="appId"/>: other apps' sandboxes on the same workspace are left running.
    /// </summary>
    public Task DestroyWorkspaceSessionAsync(string workspaceId, string appId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        return DestroyWorkspaceSessionsCoreAsync(workspaceId, appId, ct);
    }

    /// <summary>
    /// Stops this app's sandboxes on <paramref name="workspaceId"/> and confirms each one is gone, for a caller
    /// that needs the workspace free (a backup restore). Unlike
    /// <see cref="DestroyWorkspaceSessionAsync(string, string, CancellationToken)"/> it is not best-effort: a
    /// session is forgotten only after its DELETE succeeds (a <c>404</c> counts as gone). A session whose DELETE
    /// fails stays cached, so a retry deletes it, and the call then throws.
    /// </summary>
    /// <exception cref="SandboxException">At least one sandbox could not be stopped; it is still tracked.</exception>
    public async Task ReleaseWorkspaceSessionsAsync(string workspaceId, string appId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);

        bool Matches((string WorkspaceId, string AppId, bool ReadOnlyEgress, string? OwnerThreadId) key) =>
            key.WorkspaceId == workspaceId && string.Equals(key.AppId, appId, StringComparison.Ordinal);

        var entries = _sessions.Where(entry => Matches(entry.Key)).ToList();
        var failures = 0;
        SandboxException? lastFailure = null;

        // A released dedicated sandbox whose DELETE is not confirmed yet still mounts the workspace.
        (failures, lastFailure) = await DeleteRetiringAsync(
                [.. _retiringSessions.Where(entry => Matches(entry.Value))],
                ct
            )
            .ConfigureAwait(false);

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.Value.IsValueCreated)
            {
                // A create that has not started yet: there is no sandbox to stop.
                continue;
            }

            SandboxSession session;
            try
            {
                session = await entry.Value.Value.ConfigureAwait(false);
            }
            catch
            {
                // A create that failed or was cancelled left no sandbox.
                continue;
            }

            try
            {
                await ClientFor(CredentialFor(session.SessionId))
                    .DeleteAsync(session.SessionId, ct)
                    .ConfigureAwait(false);
            }
            catch (SandboxException ex) when (ex.StatusCode == 404)
            {
                // Already gone (deleted elsewhere, expired, or purged).
            }
            catch (SandboxException ex)
            {
                _logger.LogWarning(
                    "Sandbox release returned {StatusCode} for session {SessionId}; it stays tracked for a retry",
                    ex.StatusCode,
                    session.SessionId
                );
                failures++;
                lastFailure = ex;
                continue;
            }

            _logger.LogInformation("Released sandbox session {SessionId}", session.SessionId);
            // Confirmed gone. Exact removal, so a slot republished meanwhile is kept.
            if (_sessions.TryRemove(entry))
            {
                _ = _replacedSessions.TryRemove(entry.Key, out _);
            }
            await EvictSessionStateAsync(session).ConfigureAwait(false);
        }

        if (lastFailure is not null)
        {
            throw ReleaseFailure(failures, $"on workspace '{workspaceId}'", lastFailure);
        }
    }

    private static SandboxException ReleaseFailure(int failures, string scope, SandboxException lastFailure) =>
        new(
            lastFailure.Kind,
            $"{failures} sandbox(es) {scope} could not be stopped: {lastFailure.Message}",
            lastFailure.StatusCode,
            lastFailure
        )
        {
            ErrorCode = lastFailure.ErrorCode,
            Retryable = lastFailure.Retryable,
            RetryAfter = lastFailure.RetryAfter,
        };

    private async Task DestroyWorkspaceSessionsCoreAsync(string workspaceId, string? appId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);

        var matchingKeys = _sessions
            .Keys.Where(key =>
                key.WorkspaceId == workspaceId
                && (appId is null || string.Equals(key.AppId, appId, StringComparison.Ordinal))
            )
            .ToList();

        foreach (var key in matchingKeys)
        {
            // Check cancellation BEFORE removing the entry from the cache — this is the point of no
            // return. Once the entry is gone the session is committed to teardown; observing a
            // cancellation mid-teardown would forget the session while potentially leaving the remote
            // gateway session and/or its persisted secret behind (DestroySessionAsync also swallows
            // cancellation, so the caller could never reliably retry). Throwing here instead leaves the
            // remaining cache entries intact for a clean retry.
            ct.ThrowIfCancellationRequested();

            // A deliberate teardown is not a replacement. Whatever the slot was about to succeed is
            // forgotten here, so a later create for the same id reports itself as a first session
            // rather than as the successor of one the caller asked to be destroyed.
            _ = _replacedSessions.TryRemove(key, out _);

            if (!_sessions.TryRemove(key, out var lazy) || !lazy.IsValueCreated)
            {
                continue;
            }

            SandboxSession session;
            try
            {
                // Usually already complete. When a create is still in flight, wait for it: skipped, the create
                // would finish into the removed slot and leave a gateway sandbox nothing here tracks.
                session = await lazy.Value.ConfigureAwait(false);
            }
            catch
            {
                // A create that failed or was cancelled left no session to tear down.
                continue;
            }

            // The cache entry is now removed — teardown is COMMITTED. Run the gateway DELETE and the
            // per-session state eviction under CancellationToken.None so a cancellation cannot orphan the
            // remote sandbox session or its on-disk secret. DestroySessionAsync isolates its own gateway
            // failures, and the secret removal inside EvictSessionStateAsync is likewise best-effort, so
            // one cleanup step failing never skips the rest.
            //
            // Destroy BEFORE evicting per-session state: DestroySessionAsync resolves the session's
            // creating credential via CredentialFor(sessionId), so the DELETE must carry the owner's
            // X-Sbx-App-Id (a foreign/default id would be rejected 404, leaking the gateway session) —
            // and CredentialFor reads _sessionCredentials, which EvictSessionStateAsync clears.
            _ = await DestroySessionAsync(session, CancellationToken.None).ConfigureAwait(false);
            // Clear every per-session collection (reverse map, sub-agent bindings, thread routing,
            // discovery ledger, credential + client refcount, persisted secret) via the shared helper —
            // the same one InvalidateSessionAsync uses, so the two teardown paths can never diverge.
            await EvictSessionStateAsync(session).ConfigureAwait(false);
        }

        // Released dedicated sandboxes whose DELETE was refused still run on this workspace. Each stays tracked until
        // the gateway confirms it gone: forgotten after a refused DELETE, it would let the owner's next move commit
        // while it still runs. The owner's next release and a workspace release retry it.
        foreach (var (retiring, key) in _retiringSessions.ToList())
        {
            if (
                key.WorkspaceId != workspaceId
                || (appId is not null && !string.Equals(key.AppId, appId, StringComparison.Ordinal))
            )
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            try
            {
                // A refusal is logged there and left tracked; this teardown stays best-effort.
                _ = await TryDeleteRetiringAsync(retiring, key).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Deleting retiring sandbox of owner {OwnerThreadId} on workspace {WorkspaceId} failed; it stays "
                        + "tracked for a retry",
                    key.OwnerThreadId,
                    workspaceId
                );
            }
        }
    }

    /// <summary>
    /// Forgets every session on shutdown WITHOUT deleting any on the gateway: a sandbox stays paired with its
    /// conversation and retires there (the gateway stops an idle container by itself). A gateway DELETE also wipes the
    /// workspace's command output for every other sandbox on it (SBX#372). Their webhook secrets stay on disk too.
    /// Errors are logged and swallowed so disposal never throws.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;

        try
        {
            // No webhook secret is removed either: the sandbox outlives this host, and so may a command it runs. A
            // restarted host reloads the secret from disk to authenticate that command's calls. Deleting the
            // session (its conversation's delete, a workspace release) removes it.
            _sessions.Clear();
            _retiringSessions.Clear();
            _subAgentBindings.Clear();
            _sessionsById.Clear();
            _sessionVerifiedAtUtcTicks.Clear();
            _sessionThreads.Clear();
            _discoverySeen.Clear();
            _webhookEventsSeen.Clear();
            _backgroundTaskOwners.Clear();
            _sessionCredentials.Clear();
            _sessionMcpContexts.Clear();
            _sessionEnv.Clear();
            _unreportedCreations.Clear();
            _replacedSessions.Clear();
        }
        finally
        {
            // GUARANTEED final resource cleanup: even if a session-teardown step above threw, the
            // per-credential transports and the shared HttpClient must still be disposed, or disposal
            // would leak sockets. Snapshot + clear the clients under the lock, then dispose OUTSIDE it.
            // Each entry owns only its GatewayAuthHandler → forwarding pipeline; the SandboxClient over it
            // is borrowed, so disposing the client is a no-op and the forwarding handler never disposes the
            // shared transport. The shared transport is disposed last, below.
            List<SandboxClientEntry> remainingClients;
            lock (_clientsLock)
            {
                remainingClients = [.. _clients.Values];
                _clients.Clear();
            }

            try
            {
                foreach (var entry in remainingClients)
                {
                    // Isolate each entry's disposal independently: one Client.Dispose()/Transport.Dispose()
                    // throwing must not abort the loop and skip the remaining entries — nor the shared
                    // HttpClient disposal in the nested finally below — per the documented best-effort
                    // disposal contract.
                    try
                    {
                        entry.Client.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Failed to dispose a sandbox client during registry disposal; continuing."
                        );
                    }

                    try
                    {
                        entry.Transport.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Failed to dispose a sandbox transport during registry disposal; continuing."
                        );
                    }
                }
            }
            finally
            {
                _httpClient.Dispose();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Lists items the gateway has discovered for the session's workspace (the result of its
    /// background sweep of context files — sub-agents, skills, etc). Callers filter by
    /// <see cref="DiscoveredItem.Kind"/> for the kinds they care about.
    /// </summary>
    /// <param name="sessionId">Gateway session id returned by <see cref="GetOrCreateSessionAsync(WorkspaceRef, CancellationToken, SandboxCredential?)"/>.</param>
    /// <param name="ct">Cancellation token observed by the HTTP call.</param>
    /// <returns>The discovered items. Empty when the gateway reports no discoveries; never null.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the gateway returns a non-success status. The gateway status code is included so
    /// callers can correlate against gateway logs. Caller is expected to catch + log + degrade.
    /// </exception>
    public async Task<IReadOnlyList<DiscoveredItem>> ListDiscoveredAsync(
        string sessionId,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        try
        {
            var items = await ClientFor(CredentialFor(sessionId))
                .ListDiscoveredAsync(sessionId, ct)
                .ConfigureAwait(false);
            return
            [
                .. items.Select(i => new DiscoveredItem(
                    i.Kind,
                    i.Name!,
                    i.Description,
                    i.Path,
                    i.Content,
                    i.QualifiedName
                )),
            ];
        }
        catch (SandboxException ex)
        {
            // Log + throw, matching CreateSessionAsync's policy: the caller is expected to catch and
            // degrade, but we still want a server-log breadcrumb correlating the failure with gateway
            // logs by session id. The SDK never surfaces the raw gateway body (it may echo submitted
            // material), so only the status code is available as the correlation signal.
            _logger.LogError(
                "Sandbox discovered-items list failed for session {SessionId}: {StatusCode}",
                sessionId,
                ex.StatusCode
            );
            throw new InvalidOperationException(
                $"Sandbox gateway returned {ex.StatusCode} listing discovered items for " + $"session '{sessionId}'.",
                ex
            );
        }
    }

    /// <summary>
    /// Reads the text content of a file inside the session's sandbox through the gateway via the
    /// typed <see cref="SandboxClient"/> SDK's direct files API (ADR 0031 / issue #119): the SDK
    /// resolves the session's workspace mount, then issues a single
    /// <c>GET /api/v1/sandboxes/{session_id}/files/{mount_id}?path=...</c> that returns the file's exact
    /// bytes (scoped by the <c>X-Session-ID</c> header). This is the ONLY way the (local-host) backend
    /// can obtain a workspace file's content in the Docker topology — it cannot read the container's
    /// <c>/workspace</c> filesystem directly, and the discovery query API is metadata-only.
    /// </summary>
    /// <param name="sessionId">Gateway session id whose sandbox the file lives in.</param>
    /// <param name="absolutePath">Path INSIDE the sandbox — accepts a rooted
    /// <c>/workspace/CLAUDE.md</c>, the session's host path, or an already-relative
    /// <c>CLAUDE.md</c>; it is normalised to a workspace-relative path for the SDK.</param>
    /// <param name="ct">Cancellation token observed by the HTTP call.</param>
    /// <returns>
    /// The file's raw text, or <c>null</c> when the file is missing, the tool reports an error, or the
    /// call fails. Best-effort by contract: callers treat <c>null</c> as "no content" and degrade.
    /// </returns>
    public async Task<string?> ReadWorkspaceFileAsync(
        string sessionId,
        string absolutePath,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);

        // The SDK's transfer protocol addresses files by WORKSPACE-RELATIVE path and rejects rooted /
        // backslash paths; the callers here pass an in-sandbox absolute path (/workspace/CLAUDE.md) or
        // the session host path, so convert before delegating.
        var relativePath = ToWorkspaceRelativePath(sessionId, absolutePath);

        try
        {
            return await ClientFor(CredentialFor(sessionId))
                .ReadTextFileAsync(sessionId, relativePath, ct)
                .ConfigureAwait(false);
        }
        catch (SandboxException)
        {
            // Best-effort: a missing file, an evicted session, a tool-level error, or any transport
            // failure is "no content", never a thrown error — the caller (boot-time system-prompt
            // seed) degrades to no workspace instructions. A genuine caller cancellation surfaces as
            // OperationCanceledException (not a SandboxException) and is left to propagate.
            return null;
        }
    }

    /// <summary>
    /// Lists a workspace directory's rich entries (name/type/size/nameLossy) for the file browser. The
    /// <paramref name="relativePath"/> is workspace-relative (empty = root). Unlike the best-effort
    /// <see cref="ReadWorkspaceFileAsync"/>, this PROPAGATES <see cref="SandboxException"/> so the HTTP
    /// caller can map its <see cref="SandboxErrorKind"/> to a status code.
    /// </summary>
    public Task<IReadOnlyList<SandboxDirectoryEntry>> ListWorkspaceDirectoryAsync(
        string sessionId,
        string relativePath,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(relativePath);
        return ClientFor(CredentialFor(sessionId)).ListDirectoryEntriesAsync(sessionId, relativePath, ct);
    }

    /// <summary>
    /// Reads a workspace file's raw bytes (no decode) for download/preview, capping at
    /// <paramref name="maxBytes"/> (null = the 64 MiB default). Propagates <see cref="SandboxException"/>.
    /// </summary>
    public Task<byte[]> ReadWorkspaceFileBytesAsync(
        string sessionId,
        string relativePath,
        long? maxBytes,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(relativePath);
        return ClientFor(CredentialFor(sessionId)).ReadFileBytesAsync(sessionId, relativePath, maxBytes, ct);
    }

    /// <summary>
    /// Writes a workspace file's raw bytes (uploads) with the SDK's one-shot parent-directory self-heal.
    /// Propagates <see cref="SandboxException"/> (e.g. <see cref="SandboxErrorKind.Conflict"/> when the
    /// target is held by a concurrent writer).
    /// </summary>
    public Task WriteWorkspaceFileBytesAsync(
        string sessionId,
        string relativePath,
        byte[] bytes,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(bytes);
        return ClientFor(CredentialFor(sessionId)).WriteFileBytesAsync(sessionId, relativePath, bytes, ct);
    }

    /// <summary>
    /// Runs a shell command in the session's workspace via the existing execute path — the seam the file
    /// browser's delete uses (an <c>rm</c> the caller assembles from the server-verified entry type). No new
    /// gateway/SDK delete primitive is introduced; a non-zero exit is returned on the result, not thrown.
    /// </summary>
    public Task<SandboxCommandResult> ExecuteWorkspaceCommandAsync(
        string sessionId,
        SandboxCommand command,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(command);
        return ClientFor(CredentialFor(sessionId)).ExecuteAsync(sessionId, command, ct);
    }

    /// <summary>Reads byte-exact native output through the session's stored gateway credential.</summary>
    public Task<SandboxCommandBytesResult> ExecuteWorkspaceCommandBytesAsync(
        string sessionId,
        SandboxCommand command,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(command);
        return ClientFor(CredentialFor(sessionId)).ExecuteBytesAsync(sessionId, command, ct);
    }

    /// <summary>Streams a native command through the session's stored gateway credential.</summary>
    public Task<SandboxStreamResult> ExecuteWorkspaceCommandStreamingAsync(
        string sessionId,
        SandboxCommand command,
        Func<SandboxOutputChunk, CancellationToken, ValueTask> onOutput,
        ReadOnlyMemory<byte> stdin = default,
        IReadOnlyDictionary<string, string>? environment = null,
        long maxOutputBytes = 8L * 1024 * 1024,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(onOutput);
        return ClientFor(CredentialFor(sessionId))
            .ExecuteStreamingAsync(sessionId, command, onOutput, stdin, environment, maxOutputBytes, ct);
    }

    public Task<bool> SupportsStreamingAsync(string sessionId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return ClientFor(CredentialFor(sessionId)).SupportsStreamingAsync(sessionId, ct);
    }

    /// <summary>
    /// Normalises an in-sandbox path (a rooted <c>/workspace/…</c> path, the session's host path, or
    /// an already-relative path) to the workspace-relative form the SDK's transfer protocol requires.
    /// Strips a leading host-path prefix (when the session is known), then a leading
    /// <c>/workspace/</c> segment, then any residual leading slash; backslashes are normalised to
    /// forward slashes for the container filesystem.
    /// </summary>
    private string ToWorkspaceRelativePath(string sessionId, string absolutePath)
    {
        var path = absolutePath.Replace('\\', '/');

        if (_sessionsById.TryGetValue(sessionId, out var session) && !string.IsNullOrEmpty(session.HostPath))
        {
            var hostPath = session.HostPath.Replace('\\', '/').TrimEnd('/');
            if (path.StartsWith(hostPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                path = path[(hostPath.Length + 1)..];
            }
            else if (string.Equals(path, hostPath, StringComparison.OrdinalIgnoreCase))
            {
                path = string.Empty;
            }
        }

        const string WorkspacePrefix = "/workspace/";
        if (path.StartsWith(WorkspacePrefix, StringComparison.OrdinalIgnoreCase))
        {
            path = path[WorkspacePrefix.Length..];
        }

        return path.TrimStart('/');
    }

    /// <summary>
    /// Returns the <see cref="SubAgentSessionBinding"/> for the
    /// (<paramref name="sessionId"/>, <paramref name="conversationId"/>) pair, creating one on
    /// first access — seeded with <paramref name="seed"/> and remembering
    /// <paramref name="agentFactory"/> for the discovery webhook's spawn-time wiring. Subsequent
    /// calls for the same pair return the existing binding (same source, same factories), with the
    /// seed reconciled into it: seed-keyed template content is refreshed to this call's seed,
    /// while templates the webhook registered under other keys are preserved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bindings are scoped per CONVERSATION, not per session: all conversations share one sandbox
    /// session, but each gets its own catalog source seeded only with the static built-ins, so a
    /// sub-agent discovered/registered while one conversation is live does NOT leak into a new
    /// conversation that starts later. The webhook fans live discoveries out via
    /// <see cref="GetSubAgentBindingsForSession"/>.
    /// </para>
    /// <para>
    /// The seed lets the pool factory plant the built-in templates as the initial entries before
    /// the loop wires the source into <see cref="SubAgentToolProvider"/>/<see cref="SubAgentManager"/>.
    /// </para>
    /// </remarks>
    public SubAgentSessionBinding GetOrAddSubAgentBinding(
        string sessionId,
        string conversationId,
        IReadOnlyDictionary<string, SubAgentTemplate> seed,
        Func<IStreamingAgent> agentFactory
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(agentFactory);

        var conversations = _subAgentBindings.GetOrAdd(
            sessionId,
            _ => new ConcurrentDictionary<string, SubAgentSessionBinding>(StringComparer.Ordinal)
        );

        var binding = conversations.GetOrAdd(
            conversationId,
            _ => new SubAgentSessionBinding(new MutableSubAgentTemplateSource(seed), agentFactory)
        );

        return ReconcileSubAgentBindingSeed(binding, seed);
    }

    /// <summary>
    /// Creates a conversation binding or atomically refreshes both provider factories on its
    /// existing binding while preserving the conversation's template source.
    /// </summary>
    /// <remarks>
    /// Use this when recreating an agent for the same conversation. Existing
    /// <see cref="GetOrAddSubAgentBinding(string, string, IReadOnlyDictionary{string, SubAgentTemplate}, Func{IStreamingAgent})"/>
    /// overloads intentionally retain their unchanged-on-hit behavior.
    /// </remarks>
    public SubAgentSessionBinding AddOrUpdateSubAgentBinding(
        string sessionId,
        string conversationId,
        IReadOnlyDictionary<string, SubAgentTemplate> seed,
        Func<IStreamingAgent> agentFactory,
        Func<SubAgentCharacteristics, SubAgentProviderAgent>? characteristicsAgentFactory
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(agentFactory);

        var conversations = _subAgentBindings.GetOrAdd(
            sessionId,
            _ => new ConcurrentDictionary<string, SubAgentSessionBinding>(StringComparer.Ordinal)
        );

        var binding = conversations.AddOrUpdate(
            conversationId,
            _ =>
            {
                var source = new MutableSubAgentTemplateSource(seed);
                source.RebindFactories(agentFactory, characteristicsAgentFactory);
                return new SubAgentSessionBinding(source, agentFactory)
                {
                    CharacteristicsAgentFactory = characteristicsAgentFactory,
                };
            },
            (_, existing) =>
            {
                existing.Source.RebindFactories(agentFactory, characteristicsAgentFactory);
                return existing with
                {
                    AgentFactory = agentFactory,
                    CharacteristicsAgentFactory = characteristicsAgentFactory,
                };
            }
        );

        return ReconcileSubAgentBindingSeed(binding, seed);
    }

    private static SubAgentSessionBinding ReconcileSubAgentBindingSeed(
        SubAgentSessionBinding binding,
        IReadOnlyDictionary<string, SubAgentTemplate> seed
    )
    {
        // Reconcile the seed every call, OVERWRITING seed-keyed entries: the seed is the
        // conversation's own trusted, freshly built catalog, and its template CONTENT is no longer
        // build-invariant — an agent rebuild for the same conversation (mode switch, fragment
        // edit) folds the current mode's sub-agent prompt fragment into every template's
        // SystemPrompt at catalog build. First-wins here would pin the FIRST build's fragment for
        // the life of the conversation (and leak it into a later fragment-less mode). First-wins
        // remains in force for keys the seed does not carry — the templates the discovery webhook
        // registered mid-session — so the untrusted-cannot-shadow-trusted boundary holds: only
        // TryRegister (the webhook's entry point) is first-wins, and only the host's own seed
        // replaces entries.
        foreach (var kvp in seed)
        {
            binding.Source.Upsert(kvp.Key, kvp.Value);
        }

        return binding;
    }

    /// <summary>
    /// Tries to look up the sub-agent binding previously registered for the
    /// (<paramref name="sessionId"/>, <paramref name="conversationId"/>) pair via
    /// <see cref="GetOrAddSubAgentBinding(string, string, IReadOnlyDictionary{string, SubAgentTemplate}, Func{IStreamingAgent})"/>.
    /// Returns false (with <paramref name="binding"/> set to
    /// null) when no binding exists — the discovery webhook treats that as a best-effort no-op
    /// rather than an error, since the conversation may not have routed through the agent path yet.
    /// </summary>
    public bool TryGetSubAgentBinding(string sessionId, string conversationId, out SubAgentSessionBinding? binding)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(conversationId))
        {
            binding = null;
            return false;
        }

        if (_subAgentBindings.TryGetValue(sessionId, out var conversations))
        {
            return conversations.TryGetValue(conversationId, out binding);
        }

        binding = null;
        return false;
    }

    /// <summary>
    /// Returns every conversation's sub-agent binding currently registered for
    /// <paramref name="sessionId"/>. Used by the context-discovery webhook to fan a discovered
    /// sub-agent out to every conversation that is live on the shared session. Empty when no
    /// conversation has initialised the agent path for the session yet.
    /// </summary>
    public IReadOnlyList<SubAgentSessionBinding> GetSubAgentBindingsForSession(string sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        return _subAgentBindings.TryGetValue(sessionId, out var conversations) ? [.. conversations.Values] : [];
    }

    /// <summary>
    /// Tries to look up a created <see cref="SandboxSession"/> by its gateway-allocated session id.
    /// Returns false (with <paramref name="session"/> set to null) when no session has been created
    /// with that id yet — discovery callbacks that race ahead of session creation are treated as
    /// best-effort no-ops by the caller.
    /// </summary>
    public bool TryGetSessionById(string sessionId, out SandboxSession? session)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            session = null;
            return false;
        }

        return _sessionsById.TryGetValue(sessionId, out session);
    }

    /// <summary>
    /// Registers an agent-pool thread as belonging to <paramref name="sessionId"/> so the
    /// context-discovery injector can find every thread that should receive an injection event.
    /// Idempotent: re-registering the same thread is a no-op.
    /// </summary>
    public void RegisterThread(string sessionId, string threadId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);

        var set = _sessionThreads.GetOrAdd(
            sessionId,
            _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal)
        );
        _ = set.TryAdd(threadId, 0);
    }

    /// <summary>
    /// Removes an agent-pool thread's membership from <paramref name="sessionId"/>. Called by the
    /// pool's thread-removed notifier on <c>RemoveAgentAsync</c> — NOT on a mode-switch
    /// recreation (which preserves the same threadId and therefore must continue routing).
    /// Idempotent: removing an absent thread is a no-op.
    /// </summary>
    public void UnregisterThread(string sessionId, string threadId)
    {
        if (_disposed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        if (_sessionThreads.TryGetValue(sessionId, out var set))
        {
            _ = set.TryRemove(threadId, out _);
        }
    }

    /// <summary>
    /// Removes <paramref name="threadId"/> from every session's membership set. Used by the
    /// pool's <c>ThreadRemoved</c> notifier, which only knows the threadId (the pool has no
    /// session context). Walks the registry's per-session sets — small enough that an O(sessions)
    /// scan on thread teardown is preferable to maintaining a reverse map that must be kept in
    /// sync with every register/unregister call.
    /// </summary>
    public void UnregisterThreadFromAllSessions(string threadId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        // Drop this thread's membership from every session it was routed to. The discovery dedup
        // ledger is intentionally NOT cleared here: as before #198 it is cleared only on session
        // destroy/dispose (DestroyWorkspaceSessionAsync / DisposeAsync). Removing the old
        // clear-on-last-thread step also removes its check-then-act race against a concurrent
        // RegisterThread. Per-target growth within a long-lived session is bounded by the session's
        // own lifetime; per-sub-agent reclamation is deferred until the gateway can signal sub-agent
        // teardown (tracked with the gateway dependency #187).
        foreach (var set in _sessionThreads.Values)
        {
            _ = set.TryRemove(threadId, out _);
        }

        // Release the conversation's per-conversation sub-agent binding (keyed by conversation ==
        // thread id). One is created per chat, so without this they accumulate unbounded for the
        // process lifetime.
        foreach (var conversations in _subAgentBindings.Values)
        {
            _ = conversations.TryRemove(threadId, out _);
        }
    }

    /// <summary>
    /// Returns a snapshot of the thread ids currently registered against
    /// <paramref name="sessionId"/>. Empty when nothing is registered (no exception). The
    /// returned list is a copy — callers can safely iterate it without holding a registry lock.
    /// <para>
    /// This is the ROUTING view and is not exhaustive: it omits conversations known only through an
    /// established binding. Deciding whether a session is still in use — an idle wait, a retirement —
    /// requires <see cref="GetBoundThreads"/> instead.
    /// </para>
    /// </summary>
    public IReadOnlyList<string> GetThreads(string sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        return _sessionThreads.TryGetValue(sessionId, out var set) ? [.. set.Keys] : [];
    }

    /// <summary>
    /// Returns every conversation thread bound to <paramref name="sessionId"/> by EITHER index: the
    /// <c>_sessionThreads</c> routing map (see <see cref="GetThreads"/>) or a published
    /// <see cref="SandboxEstablishedBinding"/> naming this session. Empty when nothing is bound.
    /// <para>
    /// The union is the point. <c>_sessionThreads</c> is populated only when sub-agent options are
    /// present, so a plain workspace-mode conversation can hold a live session while appearing
    /// nowhere in <see cref="GetThreads"/>. Any caller that asks "is anyone still using this
    /// session?" and consults only <see cref="GetThreads"/> therefore gets a <em>false negative</em> —
    /// and because a thread absent from the pool is idle by definition, that false negative reads as
    /// "idle", which is precisely the answer that lets a session be torn down out from under a
    /// running turn.
    /// </para>
    /// <para>
    /// Use this for lifecycle decisions (idle waits, retirement). <see cref="GetThreads"/> remains
    /// correct for its own callers, which route gateway callbacks to the threads registered for
    /// routing — a deliberately narrower question.
    /// </para>
    /// </summary>
    internal IReadOnlyList<string> GetBoundThreads(string sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        var threads = new HashSet<string>(GetThreads(sessionId), StringComparer.Ordinal);

        foreach (var binding in _establishedBindings)
        {
            if (string.Equals(binding.Value.SessionId, sessionId, StringComparison.Ordinal))
            {
                _ = threads.Add(binding.Key);
            }
        }

        return [.. threads];
    }

    /// <summary>
    /// Atomically marks <c>(target, kind, path)</c> as seen for <paramref name="sessionId"/>.
    /// Returns true on the first call (caller proceeds with injection) and false on every subsequent
    /// call for the same tuple (caller drops the duplicate). Used to defend against gateway retry
    /// storms re-firing the same discovery event.
    /// </summary>
    /// <remarks>
    /// <paramref name="target"/> discriminates WHO the discovery was delivered to: a sub-agent's
    /// <c>agent_id</c> for a routed delivery, or <see cref="SessionDiscoveryTarget"/> for the session
    /// fan-out / root-file seed. Keying on it lets the primary and a sub-agent (or two sub-agents)
    /// entering the same directory each receive that directory's context exactly once.
    /// </remarks>
    public bool TryMarkDiscoverySeen(string sessionId, string target, string kind, string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (
            string.IsNullOrWhiteSpace(sessionId)
            || string.IsNullOrWhiteSpace(target)
            || string.IsNullOrWhiteSpace(kind)
            || string.IsNullOrWhiteSpace(path)
        )
        {
            return false;
        }

        var set = _discoverySeen.GetOrAdd(
            sessionId,
            _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal)
        );
        return set.TryAdd(DiscoverySeenKey(target, kind, path), 0);
    }

    /// <summary>
    /// Back-compat overload that marks <c>(kind, path)</c> under the session-level
    /// <see cref="SessionDiscoveryTarget"/> sentinel — the pre-#198 signature. Preserves the
    /// session-scoped dedup behaviour for existing/external callers that do not route to a sub-agent.
    /// </summary>
    public bool TryMarkDiscoverySeen(string sessionId, string kind, string path) =>
        TryMarkDiscoverySeen(sessionId, SessionDiscoveryTarget, kind, path);

    /// <summary>
    /// Removes exactly the one <c>(target, kind, path)</c> dedup entry for <paramref name="sessionId"/>,
    /// undoing a single <see cref="TryMarkDiscoverySeen(string, string, string, string)"/> mark. Used by
    /// the router to roll back a routed discovery it optimistically marked but could NOT deliver to a live
    /// sub-agent (all sinks returned <c>NotOwned</c>), so a later gateway redelivery can retry once the
    /// sub-agent registers — healing the pre-registration race. Precise by design: it must NOT disturb a
    /// mark a concurrent delivery placed for another path (or another target) of the same session.
    /// Thread-safe; best-effort no-op for an unknown session/key or after disposal.
    /// </summary>
    public void UnmarkDiscoverySeen(string sessionId, string target, string kind, string path)
    {
        if (
            _disposed
            || string.IsNullOrWhiteSpace(sessionId)
            || string.IsNullOrWhiteSpace(target)
            || string.IsNullOrWhiteSpace(kind)
            || string.IsNullOrWhiteSpace(path)
        )
        {
            return;
        }

        if (_discoverySeen.TryGetValue(sessionId, out var set))
        {
            _ = set.TryRemove(DiscoverySeenKey(target, kind, path), out _);
        }
    }

    /// <summary>
    /// Builds the <see cref="_discoverySeen"/> inner-set key for a <c>(target, kind, path)</c> tuple. A
    /// single builder keeps <see cref="TryMarkDiscoverySeen(string, string, string, string)"/> and
    /// <see cref="UnmarkDiscoverySeen"/> on the exact same key shape.
    /// </summary>
    private static string DiscoverySeenKey(string target, string kind, string path) => $"{target}\0{kind}\0{path}";

    /// <summary>
    /// Atomically marks unified-webhook event <paramref name="eventId"/> as accepted for
    /// <paramref name="sessionId"/>. True on the first call; false for a redelivery of the same event,
    /// which the caller acknowledges without processing again.
    /// </summary>
    public bool TryMarkWebhookEventSeen(string sessionId, string eventId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(eventId))
        {
            return false;
        }

        var set = _webhookEventsSeen.GetOrAdd(
            sessionId,
            _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal)
        );
        return set.TryAdd(eventId, 0);
    }

    /// <summary>
    /// Undoes one <see cref="TryMarkWebhookEventSeen"/> mark, so the gateway's retry of an event whose
    /// processing failed is handled instead of being dropped as a duplicate. No-op when unknown.
    /// </summary>
    public void UnmarkWebhookEventSeen(string sessionId, string eventId)
    {
        if (!_disposed && _webhookEventsSeen.TryGetValue(sessionId, out var set))
        {
            _ = set.TryRemove(eventId, out _);
        }
    }

    /// <summary>
    /// Records that conversation <paramref name="threadId"/>'s primary agent started background task
    /// <paramref name="taskId"/> on <paramref name="sessionId"/> (task ids are unique within a sandbox session).
    /// </summary>
    public void RecordBackgroundTaskOwner(string sessionId, string taskId, string threadId)
    {
        // Called from a tool result; a registry torn down mid-call has nothing left to notify, and without the
        // sandbox webhook no task_completed arrives to read the record.
        if (_disposed || !_authOptions.Webhook.UseSandboxWebhook)
        {
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);

        // First record wins: a task's owner is the conversation that started it, and no later result may move it.
        _ = _backgroundTaskOwners
            .GetOrAdd(sessionId, _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal))
            .TryAdd(taskId, threadId);
    }

    /// <inheritdoc />
    public bool HasPendingBackgroundTask(string threadId) =>
        !_disposed
        && _backgroundTaskOwners.Values.Any(owners => owners.Values.Contains(threadId, StringComparer.Ordinal));

    /// <summary>
    /// Removes and returns the conversation recorded by <see cref="RecordBackgroundTaskOwner"/> for a task
    /// that has ended. False when none was recorded (started before a restart, or by a sub-agent).
    /// </summary>
    public bool TryTakeBackgroundTaskOwner(string sessionId, string taskId, out string threadId)
    {
        threadId = string.Empty;
        if (_disposed || !_backgroundTaskOwners.TryGetValue(sessionId, out var owners))
        {
            return false;
        }

        if (!owners.TryRemove(taskId, out var owner))
        {
            return false;
        }

        threadId = owner;
        return true;
    }

    /// <summary>
    /// The exact URL the gateway is told to deliver context-discovery webhooks to (the auth-callback
    /// base plus the discovery route). Surfaced by the diagnostics endpoint so an operator can spot
    /// an unreachable/loopback callback host — the silent-failure mode where discoveries are fired
    /// by the gateway but never arrive at the app.
    /// </summary>
    public string DiscoveryWebhookUrl =>
        _authOptions.Webhook.UseSandboxWebhook
            ? SandboxWebhookUrl
            : $"{_authOptions.Webhook.CallbackBaseUrl}/api/discovery/context_discovery";

    /// <summary>
    /// The unified sandbox webhook URL (gateway ADR 0043) registered when
    /// <see cref="WebhookOptions.UseSandboxWebhook"/> is on: every subscribed event for the session is
    /// POSTed here.
    /// </summary>
    public string SandboxWebhookUrl => $"{_authOptions.Webhook.CallbackBaseUrl}/api/sandbox/webhook";

    /// <summary>The events the unified sandbox webhook subscribes to.</summary>
    internal static readonly IReadOnlyList<string> SandboxWebhookSubscriptions =
    [
        SandboxWebhookEvents.ContextDiscovery,
        SandboxWebhookEvents.TaskCompleted,
    ];

    /// <summary>
    /// True when new sandboxes register an event webhook: <see cref="WebhookOptions.RegisterEventWebhook"/>
    /// is on and a callback base URL is configured. The defaults (on, a loopback host) make this
    /// normally true. The more actionable "why is nothing arriving?" signal is the host visible in
    /// <see cref="DiscoveryWebhookUrl"/> — a loopback callback the gateway (in a container) often
    /// cannot reach.
    /// </summary>
    public bool DiscoveryEnabled =>
        _authOptions.Webhook.RegisterEventWebhook && !string.IsNullOrWhiteSpace(_authOptions.Webhook.CallbackBaseUrl);

    /// <summary>
    /// Snapshot of the ids of every gateway session currently known to the registry. Used by the
    /// diagnostics endpoint to pair live sessions against their received-discovery counts.
    /// </summary>
    public IReadOnlyCollection<string> GetActiveSessionIds()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return [.. _sessionsById.Keys];
    }

    /// <returns>Whether the gateway confirmed it gone: deleted, or already absent (<c>404</c>).</returns>
    private async Task<bool> DestroySessionAsync(SandboxSession session, CancellationToken ct = default)
    {
        try
        {
            await ClientFor(CredentialFor(session.SessionId)).DeleteAsync(session.SessionId, ct).ConfigureAwait(false);
            _logger.LogInformation("Destroyed sandbox session {SessionId}", session.SessionId);
            return true;
        }
        catch (SandboxException ex)
        {
            // Best-effort teardown: a non-success gateway status (incl. a 404 for an already-evicted
            // session) is logged and swallowed so shutdown/run-cleanup never throws.
            _logger.LogWarning(
                "Sandbox destroy returned {StatusCode} for session {SessionId}",
                ex.StatusCode,
                session.SessionId
            );
            return ex.StatusCode == 404;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to destroy sandbox session {SessionId}", session.SessionId);
            return false;
        }
    }

    /// <summary>
    /// Strips a leading Windows long-path prefix (<c>\\?\</c>, including the <c>\\?\UNC\</c> form)
    /// so the stored host path reads as a normal absolute path the model can pass to file tools.
    /// </summary>
    internal static string StripLongPathPrefix(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        const string UncPrefix = @"\\?\UNC\";
        const string Prefix = @"\\?\";

        if (path.StartsWith(UncPrefix, StringComparison.Ordinal))
        {
            // \\?\UNC\server\share -> \\server\share
            return @"\\" + path[UncPrefix.Length..];
        }

        return path.StartsWith(Prefix, StringComparison.Ordinal) ? path[Prefix.Length..] : path;
    }

    /// <summary>
    /// Builds the optional <c>auth_providers</c> + <c>network</c> blocks for the sandbox-create
    /// request from managed OAuth providers, runtime predefined keys and the appsettings-driven egress
    /// policy (<see cref="SandboxEgressPolicyCompiler"/>). Authenticated rules scope credential
    /// injection to their provider's hosts; network-only rules need no provider. Empty blocks are
    /// independently omitted from the JSON.
    /// </summary>
    /// <summary>
    /// Test seam: returns the gateway auth-provider ids the registry would attach to a
    /// sandbox-create request given the current <see cref="AuthOptions"/>. Mirrors the inputs that
    /// drive the optional gateway rule + webhook entry — useful for asserting the gating logic for
    /// each provider (e.g. m365 needs both ClientId + ClientSecret) without standing up the gateway.
    /// </summary>
    internal IReadOnlyList<string> GetAuthProviderIdsForTest() =>
        BuildAuthPolicy(_authOptions, _options, "test-secret", _predefinedKeys).Providers?.Select(p => p.Id).ToArray()
        ?? [];

    /// <summary>
    /// Test seam: the full <c>auth_providers</c> + <c>network</c> pair the registry would attach, so a
    /// test can assert the security-sensitive rule shape (host, ports, auth-provider linkage) and the
    /// webhook endpoint / cache TTL — not just the provider id.
    /// </summary>
    internal (
        IReadOnlyList<SandboxAuthProvider>? Providers,
        IReadOnlyList<SandboxNetworkRule>? Network
    ) BuildAuthProvidersForTest() => BuildAuthPolicy(_authOptions, _options, "test-secret", _predefinedKeys);

    private (
        IReadOnlyList<SandboxAuthProvider>? Providers,
        IReadOnlyList<SandboxNetworkRule>? Network
    ) BuildAuthProviders(string sessionSecret, SandboxMcpSessionContext? mcpContext, bool readOnlyEgress) =>
        // A read-only thread (a shadow review or a judge) may read GitHub but never write it: its agent can edit
        // helpers that run with the session's credentials.
        BuildAuthPolicyCore(
            _authOptions,
            _options,
            sessionSecret,
            _predefinedKeys,
            mcpContext,
            readOnlyEgress,
            readOnlyGitHub: readOnlyEgress
        );

    /// <summary>
    /// Builds the optional auth-provider and network blocks from managed OAuth providers,
    /// runtime predefined keys, and the configured egress policy. Empty blocks are independently omitted.
    /// </summary>
    /// <param name="authOptions">The managed OAuth provider and webhook configuration.</param>
    /// <param name="options">The sandbox gateway configuration, including the egress policy.</param>
    /// <param name="sessionSecret">The shared secret authenticating gateway webhook requests.</param>
    /// <param name="predefinedKeys">Optional runtime predefined egress keys.</param>
    /// <param name="readOnlyEgress">True to build read-only ADO egress: every allow rule that reaches an ADO
    /// host keeps only GET and HEAD. False (the default) builds exactly the rules every sandbox had before.</param>
    /// <param name="readOnlyAdoPostPaths">With <paramref name="readOnlyEgress"/>, exact ADO paths that may still be
    /// POSTed: only a repository's git fetch and two read-only queries (see <see cref="ReadOnlyAdoPostEndpoints"/>);
    /// any other path is refused. None of them writes.</param>
    /// <param name="readOnlyGitHub">With <paramref name="readOnlyEgress"/>, also narrow every allow rule that reaches
    /// a GitHub host to GET and HEAD, so neither a push (<c>git-receive-pack</c>) nor an API write leaves the sandbox.
    /// The path grammar cannot name one endpoint on every repository, and a git fetch (<c>git-upload-pack</c>) is a
    /// POST too, so a GitHub fetch is refused as well. ADO is narrowed as <paramref name="readOnlyEgress"/> says.</param>
    /// <returns>The auth providers and network rules, with null for each empty block.</returns>
    public static (
        IReadOnlyList<SandboxAuthProvider>? Providers,
        IReadOnlyList<SandboxNetworkRule>? Network
    ) BuildAuthPolicy(
        AuthOptions authOptions,
        SandboxGatewayOptions options,
        string sessionSecret,
        PredefinedKeyRegistry? predefinedKeys = null,
        bool readOnlyEgress = false,
        IReadOnlyList<string>? readOnlyAdoPostPaths = null,
        bool readOnlyGitHub = false
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        if (readOnlyGitHub && !readOnlyEgress)
        {
            throw new ArgumentException("Read-only GitHub only applies to read-only egress.", nameof(readOnlyGitHub));
        }
        if (readOnlyAdoPostPaths is { Count: > 0 })
        {
            if (!readOnlyEgress)
            {
                throw new ArgumentException(
                    "Read-only ADO POST paths only apply to read-only egress.",
                    nameof(readOnlyAdoPostPaths)
                );
            }
            foreach (var path in readOnlyAdoPostPaths)
            {
                ValidateReadOnlyAdoPostPath(path);
            }
        }
        return BuildAuthPolicyCore(
            authOptions,
            options,
            sessionSecret,
            predefinedKeys,
            SandboxMcpConfiguration.Snapshot(options.Mcp, options.AppId),
            readOnlyEgress,
            readOnlyAdoPostPaths,
            readOnlyGitHub
        );
    }

    /// <summary>
    /// The only ADO POST endpoints a read-only sandbox may keep, each granted at an exact path: a repository's git
    /// fetch (<c>/{org}/{project}/_git/{repo}/git-upload-pack</c>; push is <c>git-receive-pack</c>), a work-item
    /// batch read and a commit-to-PR query. They are POSTs only because their requests carry a body.
    /// </summary>
    public static readonly IReadOnlyList<string> ReadOnlyAdoPostEndpoints =
    [
        "/git-upload-pack",
        "/_apis/wit/workitemsbatch",
        "/pullrequestquery",
    ];

    private static void ValidateReadOnlyAdoPostPath(string path)
    {
        var exact =
            path.StartsWith('/')
            && path.IndexOfAny(['*', '?', '#', '\\', ' ']) < 0
            && !path.Split('/').Any(segment => segment is "." or "..");
        var endpoint = ReadOnlyAdoPostEndpoints.FirstOrDefault(suffix =>
            path.EndsWith(suffix, StringComparison.Ordinal)
        );
        if (
            !exact
            || endpoint is null
            || (endpoint == "/git-upload-pack" && !path.Contains("/_git/", StringComparison.Ordinal))
        )
        {
            throw new ArgumentException(
                $"'{path}' is not an exact read-only ADO POST path (allowed: "
                    + string.Join(", ", ReadOnlyAdoPostEndpoints)
                    + ").",
                nameof(path)
            );
        }
    }

    private static (
        IReadOnlyList<SandboxAuthProvider>? Providers,
        IReadOnlyList<SandboxNetworkRule>? Network
    ) BuildAuthPolicyCore(
        AuthOptions authOptions,
        SandboxGatewayOptions options,
        string sessionSecret,
        PredefinedKeyRegistry? predefinedKeys,
        SandboxMcpSessionContext? mcpContext,
        bool readOnlyEgress,
        IReadOnlyList<string>? readOnlyAdoPostPaths = null,
        bool readOnlyGitHub = false
    )
    {
        ArgumentNullException.ThrowIfNull(authOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(sessionSecret);

        var providers = new List<SandboxAuthProvider>();
        var rules = new List<SandboxNetworkRule>();
        var baseUrl = authOptions.Webhook.CallbackBaseUrl;

        if (!string.IsNullOrWhiteSpace(authOptions.Github.ClientId))
        {
            providers.Add(
                new SandboxAuthProvider(
                    id: "github-auth",
                    type: "webhook",
                    endpoint: $"{baseUrl}/api/auth/webhook/github",
                    gatewayAuth: sessionSecret,
                    cacheTtlSeconds: 300,
                    requiredScopes: []
                )
            );
            rules.Add(
                new SandboxNetworkRule(
                    id: "github",
                    action: "allow",
                    hosts: OAuthProviderHosts.For("github"),
                    ports: [443],
                    methods: [],
                    paths: [],
                    authProvider: "github-auth",
                    requiredScopes: [],
                    priority: 100
                )
            );
            // Network-only companion rule (SECURITY, no authProvider): the Actions run-log download
            // redirect chain (results-receiver -> a SAS-signed *.blob.core.windows.net URL) must be
            // reachable, but those hops already carry their own authorization, so the GitHub token is
            // NEVER injected here — the rule omits authProvider so the gateway allows egress without
            // calling the auth webhook. Keeping this disjoint from the github-auth rule above is what
            // stops the user's GitHub token from being sent to the receiver / Azure blob hosts.
            rules.Add(
                new SandboxNetworkRule(
                    id: "github-egress",
                    action: "allow",
                    hosts: OAuthProviderHosts.GithubEgressOnlyHosts,
                    ports: [443],
                    methods: [],
                    paths: [],
                    authProvider: null,
                    requiredScopes: [],
                    priority: 100
                )
            );
        }

        if (!string.IsNullOrWhiteSpace(authOptions.Ado.ClientId))
        {
            providers.Add(
                new SandboxAuthProvider(
                    id: "ado-auth",
                    type: "webhook",
                    endpoint: $"{baseUrl}/api/auth/webhook/ado",
                    gatewayAuth: sessionSecret,
                    cacheTtlSeconds: 300,
                    requiredScopes: []
                )
            );
            rules.Add(
                new SandboxNetworkRule(
                    id: "ado",
                    action: "allow",
                    hosts: OAuthProviderHosts.For("ado"),
                    ports: [443],
                    methods: [],
                    paths: [],
                    authProvider: "ado-auth",
                    requiredScopes: [],
                    priority: 100
                )
            );
        }

        // M365 (Microsoft Graph). Gate on both ClientId and ClientSecret: the provider stays
        // disabled when the secret is missing, so emitting the gateway rule + webhook entry in that
        // case would point to a webhook that always denies — confusing rather than helpful.
        if (
            !string.IsNullOrWhiteSpace(authOptions.M365.ClientId)
            && !string.IsNullOrWhiteSpace(authOptions.M365.ClientSecret)
        )
        {
            providers.Add(
                new SandboxAuthProvider(
                    id: "m365-auth",
                    type: "webhook",
                    endpoint: $"{baseUrl}/api/auth/webhook/m365",
                    gatewayAuth: sessionSecret,
                    cacheTtlSeconds: 300,
                    requiredScopes: []
                )
            );
            rules.Add(
                new SandboxNetworkRule(
                    id: "m365",
                    action: "allow",
                    hosts: OAuthProviderHosts.For("m365"),
                    ports: [443],
                    methods: [],
                    paths: [],
                    authProvider: "m365-auth",
                    requiredScopes: [],
                    priority: 100
                )
            );
        }

        // Predefined egress keys (issue #210): one webhook provider + host-scoped allow rule per
        // configured entry. Custom-header entries carry no token expiry, so the gateway falls back to
        // the provider cache TTL — keep it short so an edited/rotated key takes effect promptly; the
        // token-minting kinds carry the minted token's real expiry regardless.
        if (predefinedKeys is not null)
        {
            foreach (var entry in predefinedKeys.Entries)
            {
                var id = $"{PredefinedKeyRegistry.ProviderIdPrefix}{entry.Id}";
                var cacheTtlSeconds = entry.Kind == PredefinedKeyKind.CustomHeaders ? 30 : 300;
                providers.Add(
                    new SandboxAuthProvider(
                        id: id,
                        type: "webhook",
                        endpoint: $"{baseUrl}/api/auth/webhook/{id}",
                        gatewayAuth: sessionSecret,
                        cacheTtlSeconds: cacheTtlSeconds,
                        requiredScopes: []
                    )
                );
                rules.Add(
                    new SandboxNetworkRule(
                        id: id,
                        action: "allow",
                        hosts: [entry.Host],
                        ports: [entry.Port],
                        methods: [],
                        paths: [],
                        authProvider: id,
                        requiredScopes: [],
                        priority: 100
                    )
                );
            }
        }

        // MCP rules must reach their owner-bound callback, not a broad legacy credential route.
        // Consider ALL apps' bindings: otherwise app A could inherit the legacy route for app B's key.
        // Preserve unrelated hosts. A wildcard cannot safely exclude one endpoint, so require an explicit
        // operator replacement instead of silently dropping its other destinations. Replacements below
        // remain authoritative and are excluded from this generated-rule adjustment.
        if (mcpContext is not null)
        {
            var replacedIds = new HashSet<string>(
                options.Network?.Rules.Keys.AsEnumerable() ?? [],
                StringComparer.OrdinalIgnoreCase
            );
            for (var index = rules.Count - 1; index >= 0; index--)
            {
                var rule = rules[index];
                if (
                    replacedIds.Contains(rule.Id)
                    || !string.Equals(rule.Action, "allow", StringComparison.OrdinalIgnoreCase)
                )
                {
                    continue;
                }

                var overlaps = rule
                    .Hosts.Where(host =>
                        mcpContext.ProtectedEndpoints.Any(endpoint =>
                            SandboxEgressPolicyCompiler.HostsOverlap(host, endpoint.IdnHost)
                            && (rule.Ports.Count == 0 || rule.Ports.Contains(endpoint.Port))
                        )
                    )
                    .ToArray();
                if (overlaps.Length == 0)
                {
                    continue;
                }

                if (rule.AuthProvider is null || overlaps.Any(host => host.StartsWith("*", StringComparison.Ordinal)))
                {
                    throw new ArgumentException(
                        $"MCP endpoint conflicts with generated egress rule '{rule.Id}'; narrow the predefined key host, or explicitly replace/disable a managed rule through Network:Rules."
                    );
                }

                var remaining = rule.Hosts.Except(overlaps, StringComparer.OrdinalIgnoreCase).ToArray();
                if (remaining.Length == 0)
                {
                    rules.RemoveAt(index);
                }
                else
                {
                    rules[index] = new SandboxNetworkRule(
                        rule.Id,
                        rule.Action,
                        remaining,
                        rule.Ports,
                        rule.Methods,
                        rule.Paths,
                        rule.AuthProvider,
                        rule.RequiredScopes,
                        rule.Priority
                    );
                }
            }
        }

        // Configured egress policy (appsettings). Validated here as well as at host startup: a
        // programmatic consumer that builds SandboxGatewayOptions in code never runs the startup check,
        // and a bad policy must fail closed rather than reach the gateway.
        if (SandboxEgressPolicyCompiler.Validate(options) is { Count: > 0 } errors)
        {
            throw new ArgumentException(
                "Invalid sandbox egress policy: " + string.Join(" | ", errors),
                nameof(SandboxGatewayOptions)
            );
        }

        // A configured rule id that names a managed rule REPLACES it (and a disabled entry REMOVES it),
        // so an operator can retarget or switch off a built-in rule without a code change. Removal is
        // driven by the configured KEYS — enabled or not — while only enabled rules are re-added.
        if (options.Network?.Rules is { Count: > 0 } configuredRules)
        {
            var configuredIds = new HashSet<string>(configuredRules.Keys, StringComparer.OrdinalIgnoreCase);
            _ = rules.RemoveAll(r => configuredIds.Contains(r.Id));
            rules.AddRange(SandboxEgressPolicyCompiler.CompileRules(options));
        }

        providers.AddRange(SandboxEgressPolicyCompiler.CompileProviders(options, baseUrl, sessionSecret));

        // Read-only ADO egress narrows the EFFECTIVE (merged) rule set, so a configured rule that replaced
        // the managed `ado` rule, or any other allow rule that can reach an ADO host, is narrowed too.
        if (readOnlyEgress)
        {
            NarrowToReadOnly(rules, readOnlyAdoPostPaths ?? [], readOnlyGitHub);
        }

        // Precedence over the EFFECTIVE (merged) rule set. The config-only check above cannot see the
        // managed OAuth gates or the runtime predefined-key gates, and a config rule that REPLACES a
        // managed rule leaves no gate behind — so shadowing is only decidable once everything is merged.
        // The gateway hard-rejects this at sandbox-create; failing here turns an opaque 400 into a
        // message naming both rules.
        if (SandboxEgressPolicyCompiler.ValidateEffectivePrecedence(rules) is { Count: > 0 } precedenceErrors)
        {
            throw new ArgumentException(
                "Invalid sandbox egress policy: " + string.Join(" | ", precedenceErrors),
                nameof(SandboxGatewayOptions)
            );
        }

        return (providers.Count > 0 ? providers : null, rules.Count > 0 ? rules : null);
    }

    /// <summary>The only methods an allow rule that reaches ADO keeps in a read-only-egress sandbox.</summary>
    private static readonly string[] ReadOnlyMethods = ["GET", "HEAD"];

    /// <summary>
    /// Narrows every allow rule that can reach an ADO host (its hosts are empty, meaning any host, or overlap
    /// <c>OAuthProviderHosts.For("ado")</c>) to the GET and HEAD it already allowed; empty or <c>*</c> methods
    /// count as all. A rule left with no method is removed. Id, hosts, ports, paths, auth provider, scopes and
    /// priority are kept, so credential injection and precedence are unchanged. Deny rules are untouched. An
    /// allow-list rather than a deny rule: the gateway denies anything no rule allows, so a verb nobody listed
    /// (or a rule added later) cannot slip through. With <paramref name="github"/>, a rule that can reach a GitHub
    /// host (<c>OAuthProviderHosts.For("github")</c>) is narrowed the same way; the POST sibling below only ever
    /// names <c>dev.azure.com</c>.
    /// <para>
    /// Each such rule that injects a credential, reaches <c>dev.azure.com</c> and allowed POST on every path also
    /// gets a sibling, <c>{id}-read-post</c>, that allows POST only to <paramref name="postPaths"/> (exact, validated
    /// read-only endpoints, all <c>dev.azure.com</c> paths) on exactly <c>dev.azure.com</c>, with the same ports,
    /// credential and scopes. It sits one priority ahead of the rule: the rule's wildcard hosts make it a broad
    /// allow, which must come after every credential rule it could match.
    /// </para>
    /// </summary>
    internal static void NarrowToReadOnly(
        List<SandboxNetworkRule> rules,
        IReadOnlyList<string> postPaths,
        bool github = false
    )
    {
        string[] readOnlyHosts = [.. OAuthProviderHosts.For("ado"), .. github ? OAuthProviderHosts.For("github") : []];
        for (var index = rules.Count - 1; index >= 0; index--)
        {
            var rule = rules[index];
            var reaches =
                rule.Hosts.Count == 0
                || rule.Hosts.Any(host =>
                    readOnlyHosts.Any(narrowed => SandboxEgressPolicyCompiler.HostsOverlap(host, narrowed))
                );
            if (!string.Equals(rule.Action, "allow", StringComparison.OrdinalIgnoreCase) || !reaches)
            {
                continue;
            }

            var anyMethod = rule.Methods.Count == 0 || rule.Methods.Contains("*", StringComparer.Ordinal);
            string[] methods =
            [
                .. ReadOnlyMethods.Where(method =>
                    anyMethod || rule.Methods.Contains(method, StringComparer.OrdinalIgnoreCase)
                ),
            ];
            if (methods.Length == 0)
            {
                rules.RemoveAt(index);
            }
            else
            {
                rules[index] = new SandboxNetworkRule(
                    rule.Id,
                    rule.Action,
                    rule.Hosts,
                    rule.Ports,
                    methods,
                    rule.Paths,
                    rule.AuthProvider,
                    rule.RequiredScopes,
                    rule.Priority
                );
            }

            var anyPath = rule.Paths.Count == 0 || rule.Paths.Contains("*", StringComparer.Ordinal);
            if (
                postPaths.Count > 0
                && rule.AuthProvider is not null
                && anyPath
                && (anyMethod || rule.Methods.Contains("POST", StringComparer.OrdinalIgnoreCase))
                && (
                    rule.Hosts.Count == 0
                    || rule.Hosts.Any(host => SandboxEgressPolicyCompiler.HostsOverlap(host, ReadOnlyPostHost))
                )
            )
            {
                // Inserted before the rule, so the list stays in priority order.
                rules.Insert(
                    index,
                    new SandboxNetworkRule(
                        rule.Id + "-read-post",
                        rule.Action,
                        [ReadOnlyPostHost],
                        rule.Ports,
                        ["POST"],
                        postPaths,
                        rule.AuthProvider,
                        rule.RequiredScopes,
                        rule.Priority - 1
                    )
                );
            }
        }
    }

    /// <summary>The one host prepare's fetch and read queries go to; read-only POST paths are its paths.</summary>
    private const string ReadOnlyPostHost = "dev.azure.com";

    /// <summary>
    /// Builds where the gateway delivers this session's events: the unified <c>webhook</c> block when
    /// <see cref="WebhookOptions.UseSandboxWebhook"/> is on, else the legacy <c>discovery</c> block. Never
    /// both, because the gateway would then send every discovery twice, once per URL. Neither when
    /// <see cref="DiscoveryEnabled"/> is false. The URL is the public
    /// webhook base (the same one the gateway already uses for auth callbacks) plus the route; the auth
    /// value is the gateway↔webhook shared secret, sent verbatim as the <c>Authorization</c> header.
    /// SECRET — never logged.
    /// </summary>
    private (SandboxDiscoverySettings? Discovery, SandboxWebhookSettings? Webhook) BuildEventDelivery(
        string sessionSecret,
        bool includeMcp = false
    )
    {
        if (!DiscoveryEnabled)
        {
            _logger.LogInformation(
                "ContextDiscovery: no event webhook registered (Auth:Webhook:RegisterEventWebhook is off or "
                    + "PublicBaseUrl is blank), so no discovery or background-task event will arrive."
            );
            return (null, null);
        }

        var url = DiscoveryWebhookUrl;
        // Registration breadcrumb: logs WHERE the gateway will deliver discoveries so an operator
        // can correlate it against the diagnostics endpoint's received counts. NEVER logs the auth
        // value (the gateway↔webhook shared secret) — only the URL and the enabled flag.
        _logger.LogInformation(
            "ContextDiscovery: gateway will deliver discoveries to {WebhookUrl} (enabled={Enabled}, sandboxWebhook={SandboxWebhook}).",
            url,
            DiscoveryEnabled,
            _authOptions.Webhook.UseSandboxWebhook
        );
        return _authOptions.Webhook.UseSandboxWebhook
            ? (
                null,
                new SandboxWebhookSettings(
                    url,
                    sessionSecret,
                    includeMcp
                        ?
                        [
                            .. SandboxWebhookSubscriptions,
                            SandboxWebhookEvents.AuthRequest,
                            SandboxWebhookEvents.AuthPostResponseFailure,
                        ]
                        : SandboxWebhookSubscriptions
                )
            )
            : (new SandboxDiscoverySettings(url, sessionSecret), null);
    }

    /// <summary>
    /// A gateway that predates the unified webhook (v0.1.16 and older) ignores the <c>webhook</c> block, so the
    /// create succeeds and no event ever arrives. Only GET echoes the registration, so read it back once and
    /// warn when it is missing. Best effort: a failed read is logged at debug and never fails the create.
    /// </summary>
    private async Task WarnIfWebhookNotRegisteredAsync(
        SandboxClient client,
        string sessionId,
        string workspaceId,
        CancellationToken ct
    )
    {
        SandboxInfo info;
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(WebhookCheckTimeout);
            info = await client.GetAsync(sessionId, readCts.Token).ConfigureAwait(false);
        }
        // Cancellation is swallowed too: the session is already committed, so the create must still return it.
        catch (Exception ex) when (ex is SandboxException or OperationCanceledException)
        {
            _logger.LogDebug(
                ex,
                "Could not read back the sandbox webhook registration of session {SessionId}.",
                sessionId
            );
            return;
        }

        if (info.Webhook is null)
        {
            _logger.LogWarning(
                "Sandbox session {SessionId} for workspace {WorkspaceId}: the gateway did not register the sandbox "
                    + "webhook, so no context discovery or background-task event will arrive. The gateway is "
                    + "probably v0.1.16 or older; set Auth:Webhook:UseSandboxWebhook=false for it.",
                sessionId,
                workspaceId
            );
        }
    }

    private static readonly TimeSpan WebhookCheckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>One item the gateway has discovered for the workspace (a sub-agent file,
    /// a skill descriptor, …). <see cref="Kind"/> is the discriminator the caller filters by;
    /// <see cref="Path"/> is workspace-relative. <see cref="Content"/> carries the item's inline
    /// body when the gateway includes it (e.g. a marketplace sub-agent's full markdown source);
    /// <see cref="QualifiedName"/> is the plugin-qualified id (e.g.
    /// <c>code-reviewer:architecture-review</c>). Mapped from the SDK's
    /// <see cref="SandboxDiscoveredItem"/>; the <c>JsonPropertyName</c> attributes are retained only
    /// so any host that still serializes this public type keeps its snake_case wire shape.</summary>
    public sealed record DiscoveredItem(
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("content")] string? Content = null,
        [property: JsonPropertyName("qualified_name")] string? QualifiedName = null
    );
}
