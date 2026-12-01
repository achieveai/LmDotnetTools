using System.Text.Json.Serialization;
using StoredVisibility = AchieveAi.LmDotnetTools.LmCore.Identity.Visibility;

namespace LmStreaming.Sample.Models;

/// <summary>
/// Summary of a conversation for listing purposes.
/// </summary>
public record ConversationSummary
{
    public required string ThreadId { get; init; }
    public required string Title { get; init; }
    public string? Preview { get; init; }
    public required long LastUpdated { get; init; }

    /// <summary>
    /// Provider id this thread is locked to. Set on first agent creation and persisted
    /// in <c>ThreadMetadata.Properties["provider"]</c>. Null for legacy threads predating
    /// the per-conversation provider feature.
    /// </summary>
    public string? Provider { get; init; }

    /// <summary>
    /// Workspace id this thread is locked to. Set on first agent creation and persisted
    /// in <c>ThreadMetadata.Properties["workspace"]</c>. Null for legacy threads predating
    /// the per-conversation workspace feature.
    /// </summary>
    public string? Workspace { get; init; }

    /// <summary>
    /// Chat mode id this thread is bound to. Seeded on first agent creation and updated on a
    /// deliberate mode switch, persisted in <c>ThreadMetadata.Properties["mode"]</c>. Lets the client
    /// restore the conversation's bound mode after a refresh instead of falling back to the default.
    /// Null for legacy threads predating per-conversation mode persistence.
    /// </summary>
    public string? Mode { get; init; }

    /// <summary>
    /// Whether this conversation is <c>private</c>, <c>shared</c> with named people, or
    /// <c>tenant-published</c> — the STORED <c>ThreadMetadata.Visibility</c> (P1 spec 8.3) that the
    /// sharing routes flip as the first grant is added and the last one is revoked.
    /// <para>
    /// Carried here because a client cannot derive it: visibility is stored rather than computed
    /// from the roster, and a tenant-published conversation has no grants at all. This listing is
    /// the only conversation-shaped document a client reads, so a share control has nowhere else to
    /// learn it from.
    /// </para>
    /// </summary>
    public required string Visibility { get; init; }

    /// <summary>
    /// Whether THIS viewer may change who the conversation is shared with — the answer the share
    /// routes will give, decided by <c>ConversationAuthorizer</c> rather than by anything here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Viewer-scoped, like <c>SubAgentSummary.IsReadable</c>: two people listing the same
    /// conversation get different values, so this must never be cached or forwarded to a second
    /// reader. <see cref="Visibility"/> is the opposite — a stored property of the row — and cannot
    /// stand in for it: the owner and a grantee of one shared conversation both read
    /// <c>"shared"</c>, which is exactly why #482 exists.
    /// </para>
    /// <para>
    /// Deliberately NOT <c>[JsonIgnore(WhenWritingDefault)]</c>, which is how <c>IsReadable</c>
    /// carries a viewer flag. A field omitted when false would make "this viewer may not share"
    /// indistinguishable from "this server predates the field", and the client has to tell those
    /// apart: it withdraws the control on an explicit <c>false</c> and keeps the offer-then-refuse
    /// path on an absent one. Always writing it is what makes the absent case mean one thing.
    /// </para>
    /// <para>
    /// A HINT, not a gate. The server refuses a share it does not permit whatever this says
    /// (<c>ConversationsController.AddShare</c>/<c>RemoveShare</c>); this only stops the client
    /// offering a button that was always going to fail.
    /// </para>
    /// </remarks>
    public required bool CanShare { get; init; }

    /// <summary>Where this conversation was forked from; null when it is not a fork.</summary>
    public ForkOrigin? ForkedFrom { get; init; }

    /// <summary>
    /// The original conversation of this fork family - the one every fork, including a fork of a
    /// fork, nests under in the sidebar. Null when it is not a fork.
    /// </summary>
    public string? RootThreadId { get; init; }

    /// <summary>
    /// True for a deleted original kept only because forks still read its messages. The sidebar shows
    /// it as a greyed header over its forks and offers nothing else.
    /// </summary>
    public bool Deleted { get; init; }

    /// <summary>
    /// True when the conversation was provisioned headless (<c>ProvisionConversationRequest.DisableClientTools</c>),
    /// so its agent tree has neither <c>AskUserQuestion</c> nor <c>NotifyClient</c>. Always written: a caller
    /// that reuses conversations (Reviewd) treats an absent field, from a host that predates it, as false.
    /// </summary>
    public bool ClientToolsDisabled { get; init; }

    /// <summary>
    /// Renders a stored visibility for the wire. Hand-mapped the way the sharing routes hand-map
    /// <c>GrantRole</c> to <c>viewer</c>/<c>editor</c>: the enum carries no
    /// <see cref="JsonStringEnumConverter"/>, so putting it on the DTO as-is would serialize
    /// <c>0</c>/<c>1</c>/<c>2</c> and a client switching on <c>"shared"</c> would silently never
    /// match.
    /// </summary>
    /// <remarks>
    /// Null reads as private because that is already what <c>Visibility ?? Visibility.Private</c>
    /// means everywhere the server decides with it (see <c>ConversationAuthorizer</c>) — a row
    /// written before the field existed, not a default invented for the client. A visibility this
    /// method does not know throws rather than falling back to <c>private</c>: a new state reported
    /// as "shared with nobody" would be a silent misstatement about who can read the conversation.
    /// </remarks>
    public static string ToWireVisibility(StoredVisibility? visibility) =>
        visibility switch
        {
            null or StoredVisibility.Private => "private",
            StoredVisibility.Shared => "shared",
            StoredVisibility.TenantPublished => "tenant-published",
            _ => throw new ArgumentOutOfRangeException(
                nameof(visibility),
                visibility,
                "No wire name for this visibility; add one rather than letting it read as private."
            ),
        };
}

/// <summary>
/// In-memory run state for a conversation. Lets a reconnecting client decide whether to resume
/// the live stream: after switching conversations or refreshing, the backend run keeps running
/// (the agent is pooled), so a client returning to a conversation with <see cref="IsInProgress"/>
/// re-opens the WebSocket to resume the in-flight stream instead of showing a frozen partial.
/// </summary>
public record ConversationRunState
{
    public required string ThreadId { get; init; }
    public required bool IsInProgress { get; init; }
    public string? CurrentRunId { get; init; }
}

/// <summary>
/// DTO for updating conversation metadata (title, preview).
/// </summary>
public record ConversationMetadataUpdate
{
    public string? Title { get; init; }
    public string? Preview { get; init; }
}

/// <summary>
/// DTO for switching a conversation's chat mode.
/// </summary>
public record SwitchModeRequest
{
    public required string ModeId { get; init; }
}

/// <summary>
/// Response to a successful mode switch. <see cref="Warning"/> is populated (otherwise null) when the
/// switched-away agent had an armed <c>Wait</c> that the recreate discarded, so a headless caller can
/// surface that a pending park-and-wake was dropped, and when the mode's skill tiers did not fully take
/// (both texts, joined by a space, when both apply).
/// </summary>
public record SwitchModeResponse
{
    [JsonPropertyName("modeId")]
    public required string ModeId { get; init; }

    [JsonPropertyName("modeName")]
    public required string ModeName { get; init; }

    [JsonPropertyName("warning")]
    public string? Warning { get; init; }
}

/// <summary>
/// DTO for switching a conversation's provider. Unlike workspace (bound for life), a conversation's
/// provider is mutable once its run is idle — this carries the target provider id.
/// </summary>
public record SwitchProviderRequest
{
    public required string ProviderId { get; init; }
}

/// <summary>
/// Response to a successful provider switch. <see cref="Warning"/> mirrors <see cref="SwitchModeResponse.Warning"/>:
/// non-null when the recreate discarded an armed <c>Wait</c> on the thread, or when the mode's skill tiers did not
/// fully take on the rebuild.
/// </summary>
public record SwitchProviderResponse
{
    [JsonPropertyName("providerId")]
    public required string ProviderId { get; init; }

    [JsonPropertyName("warning")]
    public string? Warning { get; init; }
}

/// <summary>
/// Request to reserve a new conversation thread and lock its workspace/provider/mode as metadata,
/// without starting a live agent/sandbox session or sending a first message. Enables headless
/// callers (e.g. a REST-only integration) to provision a conversation ahead of time.
/// </summary>
public record ProvisionConversationRequest
{
    public required string WorkspaceId { get; init; }
    public required string ProviderId { get; init; }
    public required string ModeId { get; init; }

    /// <summary>Optional workspace-relative POSIX cwd for this conversation's shell/file tools. Not a filesystem jail.</summary>
    public string? WorkingDirectoryRelPath { get; init; }

    /// <summary>
    /// Optional webhook URL the sample forwards auth-required/completed/denied notifications to
    /// for this thread's provider sign-ins. Persisted alongside the registration time so the
    /// forwarder can apply a first-wins tie-break among a session's attached threads.
    /// </summary>
    public string? AuthWebhookUrl { get; init; }

    /// <summary>
    /// Optional extra system instructions for THIS conversation, appended to the mode's system prompt
    /// (after the workspace-path suffix and any discovered CLAUDE.md/AGENTS.md block) every time the
    /// thread's agent is built. Provision carries no model or tool overrides, so this is the only way a
    /// headless caller can give the hosted agent its actual task: a caller that drives a specialized run
    /// (e.g. the code-review daemon's review methodology + output contract) would otherwise send only its
    /// user turn and get a generic workspace agent that never follows the caller's protocol. Additive, not
    /// a replacement — the mode stays in charge of the workspace, tools and sub-agent catalog.
    /// </summary>
    public string? SystemPromptAppendix { get; init; }

    /// <summary>
    /// Optional model id every sub-agent spawned in THIS conversation runs on, unless the spawn itself named
    /// a <c>model</c> or a <c>modelIntelligence</c> tier. This is the channel by which a headless caller that
    /// owns the spend — the code-review daemon's <c>SubAgentModelId</c> — splits a cheap orchestrator from
    /// stronger workers: without it the caller can only pick ONE model (the conversation's provider id) and
    /// every child silently inherits it.
    /// <para>
    /// Additive and optional on purpose. A host that predates this field ignores it and every child inherits
    /// the parent exactly as before, so the property needs no schema-version bump; a caller that predates it
    /// sends nothing and gets the same. It outranks a sub-agent template's own <c>model:</c> frontmatter,
    /// because the templates live in a workspace the caller does not author and cannot read — see
    /// <c>SubAgentOptions.DefaultSubAgentModelId</c> for the full ordering.
    /// </para>
    /// <para>
    /// One documented exclusion: workflow-controller delegates. Those spawn through the separate options
    /// built by <c>BuildControllerOptions</c> in <c>Program.cs</c>, which deliberately leaves
    /// <c>DefaultSubAgentModelId</c> unset so a delegate runs on the controller's own model and keeps its
    /// already-transport-shaped inherited reasoning. So "every sub-agent in this conversation" means every
    /// sub-agent the thread's own agent spawns, not the delegates a workflow controller spawns beneath it.
    /// </para>
    /// </summary>
    public string? SubAgentModelId { get; init; }

    /// <summary>
    /// Optional reasoning effort for the conversation's root agent. <c>null</c> preserves the host/provider
    /// default. An explicit empty string requests that the host omit reasoning effort for models that reject
    /// the field. Non-empty values are capability-shaped before reaching the provider.
    /// </summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>
    /// Optional provision-layer sandbox environment variables for THIS conversation (spec §5): wins
    /// over the workspace's <see cref="Workspace.Env"/> and the mode's <see cref="ChatMode.Env"/>.
    /// Not changeable after provision. Sandbox sessions are shared per (workspace, app id), so when
    /// more than one thread activates the same session, the most recently activated thread's map is
    /// the one in effect. Never logged.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>
    /// True for a headless conversation: no client is attached, so the agent and every sub-agent it spawns
    /// get neither <c>AskUserQuestion</c> nor <c>NotifyClient</c>. A question asked with nobody to answer it
    /// parks the run forever; without the tool the model has to carry on and report what it could not
    /// decide. Default false keeps both tools, as before. Not changeable after provision.
    /// </summary>
    public bool DisableClientTools { get; init; }

    /// <summary>
    /// True for a thread whose sandbox may only read ADO: every allow rule that reaches an ADO host keeps only
    /// GET and HEAD. The thread gets its own sandbox, apart from the normal one on the same workspace and app
    /// id. Needs a sandbox-backed mode on a host with a sandbox registry (else 400
    /// <c>read_only_egress_unsupported</c>). Default false keeps today's egress. Not changeable after provision.
    /// </summary>
    public bool ReadOnlyEgress { get; init; }

    /// <summary>
    /// True for a thread that gets its own sandbox, never shared with another conversation, created with
    /// <see cref="WorkingDirectoryRelPath"/> as the gateway working directory: the agent and its sub-agents write
    /// only there, and the rest of the workspace is read-only to them. Requires a working directory and the same
    /// support (else 400 <c>working_directory_invalid</c>). <c>POST api/conversations/{threadId}/sandbox/release</c>
    /// deletes the sandbox and may move the directory. Default false keeps the shared workspace sandbox.
    /// </summary>
    public bool DedicatedSandbox { get; init; }
}

/// <summary>
/// Response to a successful <see cref="ProvisionConversationRequest"/> — carries the
/// server-generated thread id the caller uses for subsequent send/status calls.
/// </summary>
public record ProvisionConversationResponse
{
    public required string ThreadId { get; init; }

    /// <summary>
    /// True when this host recognized the root reasoning-effort contract. A caller that supplied a
    /// non-null effort can use this acknowledgement to reject a pre-contract host that silently ignored it.
    /// </summary>
    public bool ReasoningEffortAccepted { get; init; }

    /// <summary>
    /// True when this host stored <see cref="ProvisionConversationRequest.ReadOnlyEgress"/> for the thread. A
    /// caller that asked for read-only egress must refuse a reply without it: a host that predates the field
    /// ignores it and would give the thread full egress.
    /// </summary>
    public bool ReadOnlyEgressAccepted { get; init; }

    /// <summary>
    /// True when the read-only egress this host stored also narrows GitHub to GET and HEAD. A caller that asked
    /// for read-only egress must refuse a reply without it: an earlier host narrowed only ADO, so the thread could
    /// still push to GitHub.
    /// </summary>
    public bool ReadOnlyGitHubAccepted { get; init; }

    /// <summary>
    /// True when this host stored <see cref="ProvisionConversationRequest.DedicatedSandbox"/>. A caller that asked
    /// for one must refuse a reply without it: an older host would run the thread in the shared sandbox.
    /// </summary>
    public bool DedicatedSandboxAccepted { get; init; }
}

/// <summary>
/// What this host can promise about MESSAGES, independent of any one conversation. Read before the first
/// send (<c>GET api/conversations/capabilities</c>) by a caller that must not discover an incompatibility
/// from a response acknowledgement — by then the turn it asked about is already queued and running.
/// <para>
/// A host predating this endpoint answers 404, which is itself the answer: neither contract is available.
/// </para>
/// </summary>
public record ConversationCapabilitiesResponse
{
    /// <summary>Schema version of this document, so a later shape change stays detectable.</summary>
    public required int SchemaVersion { get; init; }

    /// <summary>
    /// True when <see cref="SendMessageRequest.IdempotencyKey"/> is durably honored — i.e. this host has a
    /// store that can reserve an accepted input id, which is what makes a repeated key reconcile instead of
    /// queueing a second turn. Derived from that store, not hard-coded, so it cannot advertise a promise the
    /// deployment cannot keep.
    /// </summary>
    public required bool MessageIdempotency { get; init; }

    /// <summary>
    /// True when <see cref="SendMessageRequest.SuppressSubAgentSpawning"/> is understood: the host either
    /// enforces it for the turn or refuses the send outright, and never silently ignores it. Whether the
    /// specific conversation's agent can enforce it is still decided per send.
    /// </summary>
    public required bool SpawnSuppression { get; init; }

    /// <summary>Supports tool-free correction inputs, enforcing or refusing each requested guarantee.</summary>
    public bool ActionToolSuppression { get; init; }

    /// <summary>Whether native parent publication forwarding is configured on this host.</summary>
    public bool WorkflowPublication { get; init; }

    /// <summary>Echoed only when the queried provider supports native publication forwarding.</summary>
    public string? WorkflowPublicationProviderId { get; init; }

    /// <summary>Mode with native callbacks and provider egress denial; absent on older hosts.</summary>
    public string? WorkflowPublicationModeId { get; init; }

    /// <summary>
    /// True when <see cref="ProvisionConversationRequest.ReasoningEffort"/> is understood and persisted before
    /// the hosted root agent is built. Callers check this side-effect-free capability before provisioning so an
    /// older host cannot mint an unusable orphan conversation merely to reveal that it ignored the field.
    /// </summary>
    public required bool RootReasoningEffort { get; init; }

    /// <summary>True when usage estimates account for Responses cache writes and mark missing observations incomplete.</summary>
    public bool ResponsesCacheWritePricing { get; init; }

    /// <summary>
    /// Normalized source provider ids with at least one configured, available and resolvable fallback target.
    /// This signals a potential model change for fixed-model callers. It does not promise that every target
    /// can be built or satisfy mode-specific tool requirements at runtime. An empty list means no available,
    /// resolvable configured targets were found.
    /// </summary>
    public IReadOnlyList<string> ModelFallbackSourceProviders { get; init; } = [];

    /// <summary>
    /// True when <see cref="ProvisionConversationRequest.Env"/> is understood and persisted before the
    /// hosted root agent is built, and applied as the provision-layer sandbox env (spec §5). Callers
    /// check this side-effect-free capability before provisioning so an older host cannot mint an
    /// unusable orphan conversation merely to reveal that it ignored the field.
    /// </summary>
    public required bool SandboxEnv { get; init; }

    /// <summary>
    /// True when <c>POST api/conversations/{threadId}/compaction</c> can be honored: some route runs compaction in
    /// Compact mode and the kill switch is off. Each request can still be refused for its own conversation.
    /// </summary>
    public bool ManualCompaction { get; init; }

    /// <summary>Recognizes explicit conversation cwd; unsupported providers/tools fail closed.</summary>
    public bool ConversationWorkingDirectory { get; init; }

    /// <summary>
    /// True when <see cref="ProvisionConversationRequest.DedicatedSandbox"/> and
    /// <c>POST api/conversations/{threadId}/sandbox/release</c> are supported.
    /// </summary>
    public bool DedicatedSandbox { get; init; }
}

/// <summary>Body of <c>POST api/conversations/{threadId}/sandbox/release</c>.</summary>
public record ReleaseSandboxRequest
{
    /// <summary>
    /// The working directory the conversation's next sandbox works in, relative to the workspace root, or
    /// <see langword="null"/> to keep the current one.
    /// </summary>
    public string? WorkingDirectoryRelPath { get; init; }
}

/// <summary>Reply of <c>POST api/conversations/{threadId}/sandbox/release</c>.</summary>
public record ReleaseSandboxResponse
{
    /// <summary>The working directory the conversation's next sandbox works in.</summary>
    public required string WorkingDirectoryRelPath { get; init; }
}

/// <summary>Body of <c>POST api/conversations/{threadId}/compaction</c>.</summary>
public record ManualCompactionRequest
{
    /// <summary>What the summary should keep in detail; trimmed and cut to 2000 characters. Optional.</summary>
    public string? Focus { get; init; }
}

/// <summary>A manual compaction request the agent took.</summary>
public record ManualCompactionResponse
{
    public required string RequestId { get; init; }

    /// <summary><c>queued</c> for an idle loop, <c>running</c> when an active run will apply it.</summary>
    public required string Status { get; init; }
}

/// <summary>A manual compaction request the agent did not take, answered with 409.</summary>
public record ManualCompactionRefusalResponse
{
    /// <summary>
    /// compaction_off, provider_owned_session, already_pending, in_progress, nothing_to_compact (fewer than two rows
    /// after the checkpoint, or on an idle loop only the tail the cut rules keep) or no_safe_boundary (on an idle loop,
    /// something blocks a cut right now: an open or deferred tool call, a protected run, or unsafe state).
    /// </summary>
    public required string Reason { get; init; }
}

/// <summary>
/// Request to enqueue a message onto a previously-provisioned conversation thread.
/// </summary>
public record SendMessageRequest
{
    public required string Text { get; init; }

    /// <summary>
    /// When true, the run this message drives must not be able to start NEW sub-agents (reading from and
    /// following up with already-running ones stays available). Used by a caller that has just waited on a
    /// sub-agent completion barrier and is now asking for the synthesis turn: a fresh fan-out there would
    /// reopen the barrier it just waited on.
    /// <para>
    /// The host REFUSES the send (400 <c>spawn_suppression_unsupported</c>) when the thread's agent cannot
    /// enforce this, and echoes <see cref="SendMessageResponse.SpawningSuppressed"/> when it can — so a
    /// caller talking to a host that predates this field sees no acknowledgement and can fail closed
    /// instead of assuming a guarantee it never got.
    /// </para>
    /// </summary>
    public bool SuppressSubAgentSpawning { get; init; }

    /// <summary>Disables all tools for the run consuming this format-correction input.</summary>
    public bool SuppressActionTools { get; init; }

    /// <summary>
    /// Makes this send safe to REPEAT. When supplied, the host records the input under an id derived from
    /// this key (plus the options that change what the turn does) and reconciles a repeat against its
    /// durable accepted-input ledger, so a caller whose response was lost — a socket reset, or a process
    /// that died between the host accepting and the answer arriving — recovers the SAME input instead of
    /// queueing a second (minutes-long, sub-agent-fanning) turn.
    /// <para>
    /// The key must identify one turn including its options; it is scoped to the thread, so callers only
    /// need it to be unique within a conversation. A blank key is refused (400
    /// <c>invalid_idempotency_key</c>) rather than treated as absent, and a honoured key is acknowledged
    /// via <see cref="SendMessageResponse.IdempotencyKeyHonored"/> so a caller talking to a host that
    /// predates this field can fail closed instead of retrying into a duplicate review.
    /// </para>
    /// </summary>
    public string? IdempotencyKey { get; init; }
}

/// <summary>
/// Response to a queued <see cref="SendMessageRequest"/>. Carries only the input id the caller
/// polls status by — no run id, since an injected send may fold into a run already in flight.
/// </summary>
public record SendMessageResponse
{
    public required string InputId { get; init; }
    public required bool Queued { get; init; }

    /// <summary>
    /// Acknowledgement that <see cref="SendMessageRequest.SuppressSubAgentSpawning"/> was accepted AND is
    /// enforced for the run this input drives. Absent/false means no such guarantee was made — which is
    /// exactly what a host predating the field returns, so a caller that requires it can detect the
    /// unsupported host rather than silently proceeding without suppression.
    /// </summary>
    public bool SpawningSuppressed { get; init; }

    /// <summary>Durable acknowledgment that the accepted input is enforced without tools.</summary>
    public bool ActionToolsSuppressed { get; init; }

    /// <summary>
    /// Acknowledgement that <see cref="SendMessageRequest.IdempotencyKey"/> was supplied AND applied — i.e.
    /// repeating the identical send returns this same <see cref="InputId"/> rather than queueing another
    /// turn. Absent/false is exactly what a host predating the field returns, so a caller that depends on
    /// safe retries can fail closed instead of retrying into a duplicate review.
    /// </summary>
    public bool IdempotencyKeyHonored { get; init; }
}

/// <summary>
/// Resolved status of a conversation run, polled by either <c>runId</c> or <c>inputId</c>.
/// </summary>
public record ConversationStatusResponse
{
    public required string ThreadId { get; init; }
    public string? RunId { get; init; }
    public required string Status { get; init; }
    public object? Response { get; init; }
}

/// <summary>The conversation and message a fork starts from.</summary>
public record ForkOrigin
{
    public required string ThreadId { get; init; }

    /// <summary>The last shared message; null when the fork shares nothing (it edits the first question).</summary>
    public string? MessageId { get; init; }

    /// <summary>The last shared message's Seq; 0 when the fork shares nothing.</summary>
    public required long Seq { get; init; }
}

/// <summary>
/// Body of <c>POST /api/conversations/{threadId}/fork</c>. Exactly one anchor is set.
/// </summary>
public record ForkConversationRequest
{
    /// <summary>"Fork from here": after the last message of this run.</summary>
    public string? AfterRunId { get; init; }

    /// <summary>After exactly this persisted message.</summary>
    public string? AfterMessageId { get; init; }

    /// <summary>"Edit in fork": just before this user message, whose text comes back as the prefill.</summary>
    public string? BeforeMessageId { get; init; }

    /// <summary>The fork's title; defaults to the source's title with " (fork)".</summary>
    public string? Title { get; init; }
}

/// <summary>201 body of <c>POST /api/conversations/{threadId}/fork</c>.</summary>
public record ForkConversationResponse
{
    public required string ThreadId { get; init; }
    public required string Title { get; init; }
    public required ForkOrigin ForkedFrom { get; init; }
    public required string RootThreadId { get; init; }

    /// <summary>The edited user message's text, for an edit-in-fork; null otherwise.</summary>
    public string? PrefillText { get; init; }
}

/// <summary>Body of <c>GET /api/conversations/{threadId}/branches</c>.</summary>
public record ConversationBranchesResponse
{
    public required IReadOnlyList<ConversationBranchPoint> Points { get; init; }
}

/// <summary>A message after which two or more conversations the viewer can open continue.</summary>
public record ConversationBranchPoint
{
    /// <summary>Null only for a point before the first message.</summary>
    public string? AfterMessageId { get; init; }

    /// <summary>Always sent: the client places the switcher by it when the message itself is not rendered.</summary>
    public required long AfterSeq { get; init; }

    /// <summary>Ordered: the conversation that owns the message first, then its forks by creation.</summary>
    public required IReadOnlyList<ConversationBranchOption> Options { get; init; }
}

/// <summary>One continuation at a branch point. Exactly one per point is current.</summary>
public record ConversationBranchOption
{
    public required string ThreadId { get; init; }
    public required string Title { get; init; }
    public required bool Current { get; init; }
}
