using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmAgentInfra;
using AchieveAi.LmDotnetTools.LmAgentInfra.Agents;
using AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;
using AchieveAi.LmDotnetTools.LmCore.Identity;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmCore.Utils;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.Collaboration;
using AchieveAi.LmDotnetTools.LmMultiTurn.Compaction;
using AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;
using AchieveAi.LmDotnetTools.LmMultiTurn.TodoBoard;
using AchieveAi.LmDotnetTools.LmMultiTurn.UsageAccounting;
using LmStreaming.Sample.Configuration;
using LmStreaming.Sample.Identity;
using LmStreaming.Sample.Models;
using LmStreaming.Sample.Persistence;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.WebSocket;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace LmStreaming.Sample.Controllers;

/// <summary>
/// Inbound S2S auth guard for <see cref="ConversationsController"/> (issue #153 M2). Implemented
/// directly as an attribute filter:
/// ASP.NET Core's default filter provider recognizes any controller/action attribute that implements
/// <see cref="IAsyncActionFilter"/> and runs it as-is — no <c>IFilterFactory</c>, no constructor DI,
/// no Program.cs registration required — so applying <c>[InboundS2SAuth]</c> on the controller is
/// entirely self-contained in this file.
/// <para>
/// The shared secret is read fresh on every request from <c>Auth:S2SInboundSecret</c> via
/// <see cref="HttpContext.RequestServices"/> — no caching, matching the "per-request constant-time
/// validation" design. Operators set it via the flat env var
/// <c>LMSTREAMING_S2S_INBOUND_SECRET</c>, which <c>Program.cs</c> bridges into
/// <c>Auth:S2SInboundSecret</c> at startup (the flat name does NOT bind to that section key through
/// the standard env-var provider on its own — only <c>Auth__S2SInboundSecret</c> would). When the
/// secret is unset/blank the guard is DISABLED: the keyless dev path, mirroring the sandbox gateway's
/// own <c>AUTH_ENFORCE=off</c> behavior. That state is logged as a single process-wide warning (not
/// per request) the first time it's observed.
/// </para>
/// <para>
/// SCOPE — the guard enforces only on <b>service-to-service requests</b>, identified by the presence
/// of the <see cref="HeaderName"/> (<c>X-S2S-Auth</c>) header or a caller-credential marker
/// (<see cref="SandboxCredential.AppIdHeader"/>, <c>X-Sbx-App-Id</c> — the header that triggers
/// per-caller credential passthrough). Those requests MUST present a matching <c>X-S2S-Auth</c>;
/// missing or mismatched → 401. A request carrying none of those markers is the interactive
/// same-origin browser path (the SPA calls these same <c>/api/conversations*</c> routes with plain
/// <c>fetch</c> and, correctly, no S2S secret) and is allowed through to run under the sample's own
/// gateway identity — so enabling the secret does NOT break the UI. This is deliberately a gate on
/// the credential-passthrough surface, not a blanket lock on the same-origin interactive API; see
/// <c>docs/deployment/AUTH_ENFORCE.md</c>. The comparison is constant-time
/// (<see cref="CryptographicOperations.FixedTimeEquals"/> over a SHA-256 digest of each side) — the
/// same shape as <c>AuthSharedSecret</c>, but deliberately NOT that instance: the S2S inbound secret
/// is a separate trust boundary from the gateway/webhook shared secret it guards.
/// Neither the configured secret nor the presented header value is ever logged or echoed in the response.
/// </para>
/// <para>
/// This doc used to cite a <c>decisions.md</c> file (items #1/#2, tag "BS3", and "the plan's Step
/// 10") for the design rationale above. No such file exists, and none ever did — it was a local
/// planning scratchpad kept during the #153 M2 session and never committed, so it is not
/// recoverable. The citations are dropped rather than left dangling; see #315.
/// </para>
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class InboundS2SAuthAttribute : Attribute, IAsyncActionFilter, IOrderedFilter
{
    /// <summary>
    /// Configuration key the inbound shared secret is read from. Operators set the flat env var
    /// <c>LMSTREAMING_S2S_INBOUND_SECRET</c>, which <c>Program.cs</c> bridges into this key at startup
    /// (the flat env var does not bind here on its own — only <c>Auth__S2SInboundSecret</c> would,
    /// via the standard env-var provider's <c>__</c>→<c>:</c> section mapping).
    /// </summary>
    public const string SecretConfigKey = "Auth:S2SInboundSecret";

    /// <summary>Inbound header the caller must present the shared secret in.</summary>
    public const string HeaderName = "X-S2S-Auth";

    // 0 = not yet logged, 1 = logged. Process-wide (not per-request/per-instance): whether the
    // guard is disabled doesn't vary between requests, so this avoids log spam under load while
    // still surfacing the keyless dev path at least once.
    private static int s_disabledWarningLogged;

    /// <summary>
    /// Runs ahead of MVC's model-state validation filter so an unauthenticated S2S caller is refused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ApiControllerAttribute"/> installs that filter at <c>Order = -2000</c>, and an
    /// attribute filter that does not implement <see cref="IOrderedFilter"/> sits at <c>Order = 0</c>.
    /// This one did, so on every body-taking route it guards — <c>POST /api/conversations</c>,
    /// <c>POST</c>/<c>PUT /api/workspaces</c>, the file-browser writes, and now the chat-mode
    /// mutations — a caller presenting a forged S2S credential and a malformed body was answered
    /// <c>400</c> by validation and never reached the guard. A <c>400</c> is not a refusal: it
    /// confirms the route exists, discloses its request schema, all for a caller this filter exists
    /// to turn away.
    /// </para>
    /// <para>
    /// <c>-2100</c> is not a fresh number: it is exactly what
    /// <see cref="OperatorSecretAuthAttribute.Order"/> uses, for exactly this reason. It reads
    /// request headers and configuration only, never
    /// <see cref="ActionExecutingContext.ActionArguments"/>.
    /// </para>
    /// </remarks>
    public int Order => -2100;

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var httpContext = context.HttpContext;
        var configuration = httpContext.RequestServices.GetService<IConfiguration>();
        var secret = configuration?[SecretConfigKey];

        if (string.IsNullOrWhiteSpace(secret))
        {
            WarnGuardDisabledOnce(httpContext);
            await next().ConfigureAwait(false);
            return;
        }

        // Marker-gate: only S2S requests are subject to the secret. A same-origin browser request
        // (the SPA) carries neither the S2S header nor the caller-credential marker, so it passes
        // through unchanged — enabling the secret must not turn every existing UI operation into 401.
        if (!IsServiceToServiceRequest(httpContext.Request))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var presented = httpContext.Request.Headers[HeaderName].ToString();
        if (!ConstantTimeEquals(secret, presented))
        {
            context.Result = new UnauthorizedObjectResult(new { error = "unauthorized", code = "s2s_auth_failed" });
            return;
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// True when the request presents an S2S surface marker: the <see cref="HeaderName"/> secret
    /// header itself, or the <see cref="SandboxCredential.AppIdHeader"/> caller-credential header that
    /// asks the controller to forward a distinct identity to the gateway. Either marker means the
    /// caller is acting as a service (not the same-origin SPA), so the shared secret is required.
    /// </summary>
    public static bool IsServiceToServiceRequest(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.Headers.ContainsKey(HeaderName) || request.Headers.ContainsKey(SandboxCredential.AppIdHeader);
    }

    private static void WarnGuardDisabledOnce(HttpContext httpContext)
    {
        if (Interlocked.Exchange(ref s_disabledWarningLogged, 1) != 0)
        {
            return;
        }

        var logger = httpContext.RequestServices.GetService<ILogger<InboundS2SAuthAttribute>>();
        logger?.LogWarning(
            "{ConfigKey} is not configured; the S2S inbound-auth guard is DISABLED for headless "
                + "conversation endpoints (keyless dev path). Set {EnvVar} to enforce it.",
            SecretConfigKey,
            "LMSTREAMING_S2S_INBOUND_SECRET"
        );
    }

    /// <summary>
    /// Constant-time comparison of <paramref name="presented"/> against <paramref name="expected"/>.
    /// Both sides are hashed to a fixed-width SHA-256 digest first, so the comparison neither throws
    /// on a length mismatch nor leaks the secret's length via an early-exit — mirrors
    /// <c>AuthSharedSecret</c>. Returns false when <paramref name="presented"/> is
    /// null/empty (the "missing header" case).
    /// </summary>
    /// <remarks>
    /// <c>internal</c> rather than private so the operator-secret guard on the tenant admin surface
    /// reuses this exact comparison. A second hand-written copy is how one of the two ends up
    /// comparing with <c>==</c> after a later edit.
    /// </remarks>
    internal static bool ConstantTimeEquals(string expected, string? presented)
    {
        if (string.IsNullOrEmpty(presented))
        {
            return false;
        }

        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        return CryptographicOperations.FixedTimeEquals(expectedHash, presentedHash);
    }
}

[ApiController]
[Route("api/conversations")]
[InboundS2SAuth]
public class ConversationsController(
    IConversationStore store,
    MultiTurnAgentPool agentPool,
    IChatModeStore modeStore,
    IWorkspaceStore workspaceStore,
    ProviderRegistry providerRegistry,
    ConversationStatusResolver statusResolver,
    TimeProvider timeProvider,
    WorkflowRunRegistry workflowRunRegistry,
    ConversationAuthorizer authorizer,
    ILogger<ConversationsController> logger,
    ILogger<AgentHierarchyService> hierarchyLogger,
    SubAgentScanCoverageCache scanCoverageCache,
    ConversationDescendantScanner descendantScanner,
    // Both optional and trailing. `compactionOptions` keeps its position from main so any positional
    // caller there is unaffected; the registry goes after it for the same reason on this side — the
    // tests that construct this controller directly keep compiling and a host with no sandbox
    // registry still starts. A null registry reports the capability as unsupported, which is the
    // honest answer when there is nothing that could apply env.
    CompactionOptions? compactionOptions = null,
    SandboxSessionRegistry? sandboxSessionRegistry = null,
    // THREE optional trailing parameters now. Pass them BY NAME from any hand-written call site: a
    // positional argument here binds to whichever one comes first, and when the types happen to be
    // compatible that is a silent mis-binding rather than a compile error.
    SandboxEnvApplier? envApplier = null,
    SandboxApps.SandboxAppCatalog? sandboxAppCatalog = null,
    SandboxApps.ISandboxAppModeReadiness? sandboxAppModeReadiness = null,
    PendingQuestionHub? pendingQuestions = null
) : ControllerBase
{
    /// <summary>
    /// Warning returned from a mode/provider switch that recreated the agent while a <c>Wait</c> was
    /// armed. The switch succeeds; the pending timer/park is discarded with the old trigger runtime.
    /// </summary>
    private const string ArmedWaitDiscardedWarning =
        "A pending Wait was armed on this conversation; it was discarded when the agent was recreated for the switch.";

    /// <summary>
    /// The <c>HttpContext.Items</c> key under which the agent factory notes, for the mode or provider switch it builds
    /// for, that the mode's skill tiers did not fully take (<c>CapabilityTiers.Stage.SetupWarning</c>).
    /// </summary>
    internal const string TierSetupWarningItem = "LmStreaming.SkillTiers.SetupWarning";

    /// <summary>Reason code for a raw agent-owned read that must go through the transcript route.</summary>
    internal const string AgentOwnedThreadReadCode = "use_transcript_route";

    /// <summary>Reason code for an attempt to write into a thread an agent owns.</summary>
    internal const string AgentOwnedThreadWriteCode = "agent_owned_thread";

    /// <summary>
    /// How long a REST turn (send, compaction, freeze) waits for the conversation's current agent before it answers
    /// <c>503 sandbox_unavailable</c>. The clock starts when agent resolution starts, and it covers the grantee
    /// handoff, the build, the sandbox refresh and the env reconcile. It does not cover the local store work before
    /// that (request validation, row load, authorization, mode lookup) or after it (admission of the turn), a mode
    /// or provider switch, or the WebSocket path. Set 20s below Reviewd's 120s send timeout (<c>ReviewdConfig</c>),
    /// so the 503 Reviewd retries on arrives before Reviewd gives up while that uncovered local work stays fast.
    /// Expiry ends this request only: a build already started carries on and pools the agent for the retry, and the
    /// request releases, builds and rebuilds nothing more.
    /// </summary>
    internal static readonly TimeSpan AgentResolutionBudget = TimeSpan.FromSeconds(100);

    private async Task<bool> BuilderModeAvailableAsync(string workspaceId, CancellationToken ct) =>
        sandboxAppCatalog is not null
        && sandboxAppModeReadiness is not null
        && sandboxAppCatalog.IsAvailableFor(
            Request.Host.Host,
            Request.IsHttps,
            authorizer.IsEnforced,
            Request.Host.Port
        )
        && await sandboxAppModeReadiness.IsReadyAsync(workspaceId, ct);

    /// <summary>
    /// The hierarchy/transcript reader shared with the in-agent <c>GetAgentTranscript</c> tool (#244).
    /// Composed from this controller's own dependencies rather than injected as itself — what matters is
    /// that HTTP and the tool resolve every access decision through the same code. It holds no state of
    /// its own, but <c>scanCoverageCache</c> IS a shared singleton: this controller instance (like
    /// <see cref="AgentHierarchyService"/> itself) is rebuilt fresh on every request, so the cache is the
    /// one thing that lets a repeated poll remember a persisted child roster this same code already
    /// scanned for on an earlier request instead of rescanning it every time.
    /// </summary>
    private readonly AgentHierarchyService _hierarchy = new(
        agentPool,
        workflowRunRegistry,
        store,
        hierarchyLogger,
        scanCoverageCache
    );

    /// <summary>
    /// Error surfaced when a mode/provider switch is HARD-blocked (issue #246) because the
    /// conversation has an unanswered <c>AskUserQuestion</c> parked. Unlike an armed <c>Wait</c>
    /// (warn-only — the switch proceeds and the client is merely told what was discarded), recreating
    /// the agent here would silently orphan a question the human hasn't answered yet, with no
    /// surviving deferred call for the client to resolve against. The switch must be rejected, not
    /// merely warned about.
    /// </summary>
    private const string PendingAskUserQuestionBlockedMessage =
        "Cannot switch mode/provider while an AskUserQuestion is awaiting the user's answer.";

    /// <summary>
    /// Reserves a new conversation thread and locks its workspace/provider/mode as metadata, without
    /// starting a live agent/sandbox session. Enables a headless caller to provision a conversation
    /// ahead of the first message, so the server (not the caller) mints the thread id.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Provision(
        [FromBody] ProvisionConversationRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        if (
            request.ReasoningEffort is { Length: > 0 } reasoningEffort
            && !ConversationRootReasoningEffort.TryParse(reasoningEffort, out _)
        )
        {
            return BadRequest(
                new
                {
                    error = "reasoning_effort_invalid",
                    code = "reasoning_effort_invalid",
                    detail = "ReasoningEffort must be empty or one of: low, medium, high, xhigh.",
                }
            );
        }

        try
        {
            SandboxEnvRules.Validate(request.Env, "provision");
        }
        catch (SandboxEnvValidationException ex)
        {
            // Validated BEFORE any store write, so a rejected provision never leaves a half-created
            // thread behind — nothing is stored.
            return BadRequest(
                new
                {
                    error = ex.Message,
                    code = "invalid_env",
                    layer = ex.Layer,
                    keys = ex.Keys,
                }
            );
        }

        var workspace = await workspaceStore.GetAsync(request.WorkspaceId, ct);
        if (workspace == null)
        {
            return NotFound(new { error = $"Workspace '{request.WorkspaceId}' not found." });
        }

        var mode = await modeStore.GetModeAsync(request.ModeId, ct);
        if (mode == null)
        {
            return NotFound(new { error = $"Mode '{request.ModeId}' not found." });
        }
        if (
            mode.Id == SystemChatModes.MiniWebAppBuilderModeId
            && !await BuilderModeAvailableAsync(request.WorkspaceId, ct)
        )
            return NotFound();

        if (!providerRegistry.IsAvailable(request.ProviderId))
        {
            var reason = providerRegistry.IsKnown(request.ProviderId)
                ? $"Provider '{request.ProviderId}' is currently unavailable."
                : $"Provider '{request.ProviderId}' is not a known provider.";
            logger.LogWarning(
                "Provision rejected: provider {ProviderId} unavailable ({Reason})",
                request.ProviderId,
                reason
            );
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "provider_unavailable",
                    code = "provider_unavailable",
                    providerId = request.ProviderId,
                    detail = reason,
                }
            );
        }

        string? workingDirectory = null;
        if (request.WorkingDirectoryRelPath is not null)
        {
            try
            {
                workingDirectory = ConversationWorkingDirectory.Validate(request.WorkingDirectoryRelPath);
                ConversationWorkingDirectory.EnsureSupported(
                    request.ProviderId,
                    ModeCapabilities.Resolve(mode.EnabledCapabilityTools).NeedsSandbox
                );
                if (sandboxSessionRegistry is null)
                {
                    throw new ArgumentException("Sandbox registry is unavailable for explicit working directory.");
                }
            }
            catch (ArgumentException ex)
            {
                return BadRequest(
                    new
                    {
                        error = "working_directory_invalid",
                        code = "working_directory_invalid",
                        detail = ex.Message,
                    }
                );
            }
        }

        // A dedicated sandbox is created with the conversation's working directory as its gateway working
        // directory, so it needs one, and the support checked above for it.
        if (request.DedicatedSandbox && workingDirectory is null)
        {
            return BadRequest(
                new
                {
                    error = "working_directory_invalid",
                    code = "working_directory_invalid",
                    detail = "DedicatedSandbox needs a WorkingDirectoryRelPath: it is the only place the sandbox lets the agent write.",
                }
            );
        }

        // ...and that directory becomes its write jail, so it must lie inside the workspace's own one, as building
        // the agent will check. Refused here, before anything is stored or acknowledged.
        if (request.DedicatedSandbox)
        {
            try
            {
                workingDirectory = ConversationDedicatedSandbox.ResolveWorkingDir(
                    workingDirectory!,
                    workspace.WorkingDir
                );
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(
                    new
                    {
                        error = "working_directory_invalid",
                        code = "working_directory_invalid",
                        detail = ex.Message,
                    }
                );
            }

            // Building the agent refuses it too; refused here, before anything is stored or acknowledged.
            if (
                ConversationDedicatedSandbox.ModeRefusal(ModeCapabilities.Resolve(mode.EnabledCapabilityTools)) is
                { } modeRefusal
            )
            {
                return DedicatedModeUnsupported(modeRefusal, threadId: null);
            }
        }

        // Fail loudly rather than store a bit nothing would enforce: only a sandbox-backed mode on a host
        // with a sandbox registry gives the thread a sandbox whose egress the flag narrows.
        if (
            request.ReadOnlyEgress
            && (sandboxSessionRegistry is null || !ModeCapabilities.Resolve(mode.EnabledCapabilityTools).NeedsSandbox)
        )
        {
            return BadRequest(
                new
                {
                    error = "read_only_egress_unsupported",
                    code = "read_only_egress_unsupported",
                    detail = sandboxSessionRegistry is null
                        ? "ReadOnlyEgress needs a sandbox, and this host has no sandbox registry."
                        : $"ReadOnlyEgress needs a sandbox-backed mode; mode '{mode.Id}' runs without a sandbox.",
                }
            );
        }

        var now = DateTimeOffset.UtcNow;

        // The epoch-millisecond segment is load-bearing, not decoration: it is the ONLY record of
        // when a conversation was created. ThreadMetadata has no CreatedAt column, and LastUpdated
        // is bumped on every completed run, so ConversationListOptions.CreationTimestampOf reads
        // creation order back out of this id. Minting a bare "thread-{guid:N}" here - as this did
        // when server-side provisioning landed - makes that parse fail and silently degrades the
        // Created sort to LastUpdated for every conversation the app creates, which is the mutable
        // key Created exists to avoid.
        var threadId = $"thread-{now.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";

        await store.UpdateMetadataAsync(
            threadId,
            existing =>
            {
                var propertiesBuilder =
                    existing?.Properties?.ToBuilder() ?? ImmutableDictionary.CreateBuilder<string, object>();

                // Stored trimmed: every later reader (the pool, the release route) sees the id that was checked.
                propertiesBuilder[MultiTurnAgentPool.ProviderPropertyKey] = request.ProviderId.Trim();
                propertiesBuilder[MultiTurnAgentPool.WorkspacePropertyKey] = request.WorkspaceId;
                propertiesBuilder[MultiTurnAgentPool.ModePropertyKey] = request.ModeId;
                if (workingDirectory is not null)
                {
                    propertiesBuilder[ConversationWorkingDirectory.PropertyKey] = workingDirectory;
                }

                if (!string.IsNullOrWhiteSpace(request.SystemPromptAppendix))
                {
                    propertiesBuilder[SystemPromptAugmenter.AppendixPropertyKey] = request.SystemPromptAppendix;
                }

                if (!string.IsNullOrWhiteSpace(request.SubAgentModelId))
                {
                    propertiesBuilder[ConversationSubAgentModel.PropertyKey] = request.SubAgentModelId;
                }

                if (request.DisableClientTools)
                {
                    propertiesBuilder[ConversationClientTools.PropertyKey] = true;
                }

                if (request.ReadOnlyEgress)
                {
                    propertiesBuilder[ConversationReadOnlyEgress.PropertyKey] = true;
                }

                if (request.DedicatedSandbox)
                {
                    propertiesBuilder[ConversationDedicatedSandbox.PropertyKey] = true;
                }

                if (request.Env is { Count: > 0 })
                {
                    propertiesBuilder[ConversationSandboxEnv.PropertyKey] = new Dictionary<string, string>(
                        request.Env,
                        StringComparer.Ordinal
                    );
                }

                // Null means no caller override. Empty is intentionally persisted: it is the explicit
                // "omit effort" value and must remain distinguishable from an absent property.
                if (request.ReasoningEffort is not null)
                {
                    propertiesBuilder[ConversationRootReasoningEffort.PropertyKey] = request.ReasoningEffort;
                }

                if (!string.IsNullOrWhiteSpace(request.AuthWebhookUrl))
                {
                    propertiesBuilder["sample.authWebhookUrl"] = request.AuthWebhookUrl;
                    propertiesBuilder["sample.authWebhookProviderId"] = request.ProviderId;
                    propertiesBuilder["sample.authWebhookRegisteredAt"] = now.ToUnixTimeMilliseconds();
                }

                // Ownership is stamped HERE, at creation, not by a later repair (spec 8.3, and
                // this is what closes #162). The startup repair exists for rows written before
                // identity did; a row this build creates must never need it.
                return authorizer.StampOwnership(
                    new ThreadMetadata
                    {
                        ThreadId = threadId,
                        CurrentRunId = existing?.CurrentRunId,
                        LatestRunId = existing?.LatestRunId,
                        LastUpdated = now.ToUnixTimeMilliseconds(),
                        SessionMappings = existing?.SessionMappings,
                        Properties = propertiesBuilder.ToImmutable(),
                        TenantId = existing?.TenantId,
                        OwnerUserId = existing?.OwnerUserId,
                        OwnerAppId = existing?.OwnerAppId,
                        Visibility = existing?.Visibility,
                    }
                );
            },
            ct
        );

        return Ok(
            new ProvisionConversationResponse
            {
                ThreadId = threadId,
                ReasoningEffortAccepted = request.ReasoningEffort is not null,
                ReadOnlyEgressAccepted = request.ReadOnlyEgress,
                ReadOnlyGitHubAccepted = request.ReadOnlyEgress,
                DedicatedSandboxAccepted = request.DedicatedSandbox,
            }
        );
    }

    /// <summary>
    /// One page of the conversation sidebar.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Listing is a FILTER, not a loop (spec 7.5): BOTH narrowings are pushed into the store so the
    /// page is trimmed by the query. This comment used to say that about the scope alone while the
    /// very next statement filtered agent-owned threads out of the already-trimmed page, and that
    /// was the bug. <c>LastUpdated</c> is bumped on every completed run and background sub-agent and
    /// workflow runs are constant, so <c>subagent-*</c>/<c>workflow-*</c> rows crowd the front of a
    /// last-updated ordering: on a live deployment of 302 threads, 256 of them agent-owned, a
    /// top-50 page arrived holding 45 agent-owned rows and the sidebar rendered five real
    /// conversations. Everything older was simply gone, and nothing anywhere said a page had been
    /// trimmed.
    /// </para>
    /// <para>
    /// The exclusion travels as <see cref="ConversationListOptions"/> rather than being folded into
    /// the scope, because the two answer different questions - what this SURFACE is asking for
    /// versus what this CALLER is allowed to see. That type documents the separation.
    /// </para>
    /// <para>
    /// An unrecognised <paramref name="sort"/>, a negative <paramref name="offset"/> or an
    /// out-of-range <paramref name="limit"/> is a 400, never a silent fall back to the default: a
    /// silently ignored sort parameter is indistinguishable from a working one, so a client that
    /// misspells it would see a plausible list forever and never learn its ordering was never
    /// applied.
    /// </para>
    /// </remarks>
    /// <param name="limit">Page size, 1..1000. Defaults to the sidebar's page size.</param>
    /// <param name="offset">Rows to skip. Must not be negative.</param>
    /// <param name="sort"><c>lastUsed</c> (default) or <c>created</c>, case-insensitive.</param>
    /// <param name="includeDeleted">
    /// Also list deleted conversations kept for their forks, marked <c>deleted</c>. Off by default:
    /// they cannot be opened, and a client that does not know the marker would offer them.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    public async Task<IActionResult> List(
        int limit = 30,
        int offset = 0,
        string? sort = null,
        bool includeDeleted = false,
        CancellationToken ct = default
    )
    {
        try
        {
            return await ListCoreAsync(limit, offset, sort, includeDeleted, ct);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation(
                "Conversation list canceled: request aborted {RequestAborted}, action token canceled {ActionTokenCanceled}, "
                    + "response started {ResponseStarted}, request {RequestId}",
                HttpContext?.RequestAborted.IsCancellationRequested ?? false,
                ct.IsCancellationRequested,
                HttpContext?.Response.HasStarted ?? false,
                HttpContext?.TraceIdentifier
            );
            throw;
        }
    }

    private async Task<IActionResult> ListCoreAsync(
        int limit,
        int offset,
        string? sort,
        bool includeDeleted,
        CancellationToken ct
    )
    {
        if (limit is < MinListLimit or > MaxListLimit)
        {
            return BadRequest(
                new { error = $"limit must be between {MinListLimit} and {MaxListLimit}.", code = "invalid_limit" }
            );
        }

        if (offset < 0)
        {
            return BadRequest(new { error = "offset must not be negative.", code = "invalid_offset" });
        }

        if (!TryParseSortOrder(sort, out var sortOrder))
        {
            return BadRequest(
                new { error = $"Unknown sort '{sort}'. Expected 'lastUsed' or 'created'.", code = "invalid_sort" }
            );
        }

        // Sub-agent and workflow-controller conversations use the sample's reserved agent-owned
        // thread-id space and are surfaced only through the sub-agent panel (GET .../subagents +
        // /ws/subagent). They must not leak into the primary conversation sidebar (nor be
        // auto-selected on load) - and the STORE, not this method, is where that is decided, so the
        // page comes back full of rows the sidebar can actually show.
        var options = new ConversationListOptions
        {
            ExcludedThreadIdPrefixes = SubAgentSummary.AgentOwnedThreadIdPrefixes,
            SortOrder = sortOrder,
            ExcludeDeleted = !includeDeleted,
        };

        var scope = await authorizer.CreateListScopeAsync(ct);
        var threads = await store.ListConversationRowsAsync(
            new HashSet<string>(StringComparer.Ordinal)
            {
                "title",
                "preview",
                MultiTurnAgentPool.ProviderPropertyKey,
                MultiTurnAgentPool.WorkspacePropertyKey,
                MultiTurnAgentPool.ModePropertyKey,
                ConversationLineage.PropertyKey,
                ConversationClientTools.PropertyKey,
            },
            scope,
            limit,
            offset,
            options,
            ct
        );

        // NOTE: there is deliberately no .Where(!IsAgentOwnedThreadId) here. That post-filter is
        // what `options` above replaces, and reinstating it would not be redundant - it would be
        // the bug again. A page is a contract about COUNT: dropping rows after the store has
        // already applied limit/offset returns short pages, and because agent-owned rows crowd the
        // front of a last-updated ordering it returned a nearly EMPTY one. Exclude in the store,
        // where the whole candidate set is still in hand, or not at all.

        // Materialized here rather than projected lazily, as ListShares does at the end of its own
        // projection. ToWireVisibility throws on a visibility it has no name for, and a lazy
        // enumerable would defer that throw to response serialization - truncating a 200 mid-body
        // rather than failing as a clean 500. Nothing produces that today; this decides how it fails
        // if a fourth member is ever added without a wire name.
        var result = new List<ConversationSummary>(threads.Count);

        foreach (var t in threads)
        {
            // #482/#487. A LOOP, unlike the scope above, and unavoidably so: the listing filter
            // answers "may this viewer SEE the row", one question for the whole page, while canShare
            // answers "may this viewer SHARE this row", which the rights table decides per row from
            // the row's own owner and visibility (an owner may share a private conversation and not a
            // published one). The row loaded for the listing is the same ThreadMetadata the point
            // read would load, so this costs no extra store round trip.
            //
            // Through the authorizer rather than by comparing OwnerUserId here. Re-deriving it would
            // put a second, drifting copy of spec 7.4.1 in a controller, and the copy would be wrong
            // immediately: an owner may not re-share a tenant-published conversation, and a tenant
            // admin - who can see every row on this page - may not share any of them.
            //
            // Through the CAPABILITY seam (#487), not AuthorizeAsync: this is a display-time probe,
            // not an access attempt. So it writes NO attempt-grade audit record - a page load used to
            // emit one Security/Warning deny per row an admin could not share, noise an operator
            // could not tell from real refused attempts - and it consults the grant batch the scope
            // already resolved rather than re-querying grants once per row.
            var canShare = await authorizer.MayShareForListingAsync(t, scope?.GrantedThreadIds, ct);
            var lineage = ConversationLineage.Read(t);

            result.Add(
                new ConversationSummary
                {
                    ThreadId = t.ThreadId,
                    Title =
                        t.Properties?.TryGetValue("title", out var titleObj) == true
                            ? titleObj?.ToString() ?? "New Conversation"
                            : "New Conversation",
                    Preview =
                        t.Properties?.TryGetValue("preview", out var previewObj) == true
                            ? previewObj?.ToString()
                            : null,
                    LastUpdated = t.LastUpdated,
                    Provider =
                        t.Properties?.TryGetValue(MultiTurnAgentPool.ProviderPropertyKey, out var providerObj) == true
                            ? providerObj?.ToString()
                            : null,
                    Workspace =
                        t.Properties?.TryGetValue(MultiTurnAgentPool.WorkspacePropertyKey, out var workspaceObj) == true
                            ? workspaceObj?.ToString()
                            : null,
                    Mode =
                        t.Properties?.TryGetValue(MultiTurnAgentPool.ModePropertyKey, out var modeObj) == true
                            ? modeObj?.ToString()
                            : null,
                    // Read straight off the row rather than out of Properties: visibility is a
                    // first-class stamped field (spec 8.3), and it is what the share control reflects.
                    Visibility = ConversationSummary.ToWireVisibility(t.Visibility),
                    CanShare = canShare,
                    ForkedFrom = lineage?.ForkedFrom is { } origin ? ToForkOrigin(origin) : null,
                    RootThreadId = lineage?.ForkedFrom is null ? null : lineage.RootThreadId,
                    Deleted = lineage?.DeletedAt is not null,
                    ClientToolsDisabled = ConversationClientTools.IsDisabled(t.Properties),
                }
            );
        }

        return Ok(result);
    }

    /// <summary>Smallest page the sidebar may ask for. Zero would be a page that can never fill.</summary>
    private const int MinListLimit = 1;

    /// <summary>
    /// Bound summary response size while allowing the inbox to avoid repeated full metadata scans.
    /// The file store reads the whole metadata corpus for every page, regardless of this limit.
    /// </summary>
    private const int MaxListLimit = 1000;

    /// <summary>
    /// Resolves the <c>sort</c> query parameter, rejecting anything it does not recognise.
    /// </summary>
    /// <remarks>
    /// Absent (or blank) means <see cref="ConversationSortOrder.LastUsed"/>, which is the ordering
    /// every caller got before the parameter existed. Anything else that is not one of the two known
    /// spellings returns false so the route can answer 400 - falling back to the default there would
    /// serve a correct-looking list in the wrong order, with no way for the client to tell.
    /// </remarks>
    /// <param name="sort">The raw query value.</param>
    /// <param name="sortOrder">
    /// The resolved order; <see cref="ConversationSortOrder.LastUsed"/> when this returns false.
    /// </param>
    private static bool TryParseSortOrder(string? sort, out ConversationSortOrder sortOrder)
    {
        sortOrder = ConversationSortOrder.LastUsed;

        if (string.IsNullOrWhiteSpace(sort))
        {
            return true;
        }

        if (string.Equals(sort, "lastUsed", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(sort, "created", StringComparison.OrdinalIgnoreCase))
        {
            sortOrder = ConversationSortOrder.Created;
            return true;
        }

        return false;
    }

    private static readonly JsonSerializerOptions NormalizeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
        Converters = { new IMessageJsonConverter() },
    };

    /// <summary>
    /// Returns a conversation's persisted transcript for its own client.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An agent-owned thread (<c>subagent-*</c>/<c>workflow-*</c>) is some agent's transcript, and #244
    /// decides who may read one. So this raw route answers agent-owned threads ONLY for a caller that
    /// presents no agent or service identity at all — the conversation's own browser client, which is
    /// how the sub-agent tab loads its history and why that path is unchanged. A caller that names a
    /// <paramref name="viewer"/>, or that presents an S2S/caller-credential header, is a machine caller
    /// and is sent to <see cref="GetAgentTranscript"/>, which applies the transcript policy and excludes
    /// reasoning. Without that, an agent could simply read the raw route instead of the checked one and
    /// the policy would decide nothing.
    /// </para>
    /// <para>
    /// This is a boundary, not authentication: the sample's HTTP API is unauthenticated, so a caller
    /// that presents no identity is TAKEN to be the human's client. What the guard removes is the
    /// ability to hold an agent identity and still bypass the check that identity is subject to.
    /// Ordinary (root) conversations are untouched — they keep the legacy read, reasoning included.
    /// </para>
    /// </remarks>
    [HttpGet("{threadId}/messages")]
    public async Task<IActionResult> GetMessages(string threadId, string? viewer = null, CancellationToken ct = default)
    {
        if (RefuseMachineCaller(threadId, AgentOwnedThreadReadCode, viewer) is { } refusal)
        {
            return refusal;
        }

        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        var messages = await store.LoadMessagesAsync(threadId, ct);

        // Normalize messageJson to ensure consistent discriminators
        // (e.g., legacy "server_tool_use" → "tool_call" with execution_target).
        var normalized = messages
            .Select(m =>
            {
                try
                {
                    var msg = JsonSerializer.Deserialize<IMessage>(m.MessageJson, NormalizeOptions);
                    if (msg == null)
                    {
                        return m;
                    }

                    // The experimental elapsed-time notice is for the model only: it is persisted so it
                    // stays in future context, but the browser never renders it, live or on reload.
                    if (ElapsedTimeNotice.IsNotice(msg) || msg is ReasoningMessage { EncryptedOrigin: not null })
                    {
                        return null;
                    }

                    // Fix legacy "{}{"query":"..."}" args from the content_block_start bug.
                    msg = FixLegacyDoubledArgs(msg);

                    var newJson = JsonSerializer.Serialize(msg, msg.GetType(), NormalizeOptions);
                    return m with { MessageJson = newJson };
                }
                catch
                {
                    return m;
                }
            })
            .Where(m => m is not null)
            .ToList();

        return Ok(normalized);
    }

    /// <summary>
    /// Refuses a machine caller that addressed an agent-owned thread on a raw, unchecked route, or null
    /// when the request may proceed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One rule, applied by every raw route that can read an agent's words or change an agent's thread,
    /// so the surface cannot be widened one action at a time: a caller that names a
    /// <paramref name="viewer"/> or presents a service/caller-credential header is not the conversation's
    /// browser, and an agent-owned thread is some agent's — reachable only through
    /// <see cref="GetAgentTranscript"/>, which applies the #244 policy. Ordinary root conversations are
    /// never affected, and a caller presenting no identity keeps the exact legacy behaviour, so the
    /// interactive client is untouched.
    /// </para>
    /// <para>
    /// The body carries a content-free reason code and nothing else — a refusal must not disclose the
    /// name, task, or existence of what it refuses.
    /// </para>
    /// </remarks>
    /// <param name="threadId">The thread the request addressed.</param>
    /// <param name="code">
    /// <see cref="AgentOwnedThreadReadCode"/> when the route would disclose an agent's content,
    /// <see cref="AgentOwnedThreadWriteCode"/> when it would change an agent's thread.
    /// </param>
    /// <param name="viewer">The agent the caller reads as, when the route accepts one.</param>
    private ObjectResult? RefuseMachineCaller(string threadId, string code, string? viewer = null) =>
        SubAgentSummary.IsAgentOwnedThreadId(threadId) && IsMachineCaller(viewer)
            ? StatusCode(StatusCodes.Status403Forbidden, new { error = "forbidden", code })
            : null;

    /// <summary>
    /// Whether this request identifies its caller as something other than the conversation's own
    /// browser client: it names the agent it reads as, or it carries a service/caller-credential
    /// header. <c>HttpContext</c> is null when an action is invoked directly (a unit test constructing
    /// the controller without an MVC pipeline), which is treated as "no header" rather than dereferenced.
    /// </summary>
    private bool IsMachineCaller(string? viewer) =>
        viewer is not null
        || (HttpContext?.Request is { } request && InboundS2SAuthAttribute.IsServiceToServiceRequest(request));

    /// <summary>
    /// Returns the persisted conversation-wide token usage &amp; cost aggregate (#196): totals plus the
    /// per-model breakdown, including usage from sub-agents and workflow descendants. A client that
    /// re-opens a conversation reads this to show real usage that survives reload; headless clients use
    /// it to retrieve spend without a live stream. Returns 404 when no usage has been recorded yet.
    /// </summary>
    [HttpGet("{threadId}/usage")]
    public async Task<IActionResult> GetUsage(
        string threadId,
        CancellationToken ct = default,
        [FromServices] IPricingResolver? pricingResolver = null
    )
    {
        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        var usage = await ConversationUsageProjection.LoadAsync(store, threadId, ct, pricingResolver);
        return usage is null ? NotFound() : Ok(usage);
    }

    /// <summary>
    /// Returns the conversation's context report (#681): one row per agent — the root and every persisted
    /// descendant — carrying its latest context observation (estimated or measured input against the
    /// model's window), freshness, cache temperature, compaction state and per-execution usage, plus the
    /// root cost total. Content-free: the payload names sizes and ids, never the rows they measure.
    /// </summary>
    /// <remarks>
    /// Read from durable state, so it answers the same after a restart or reconnect; a pooled loop's
    /// in-memory observation wins over the persisted one for its own row and reads <c>Fresh</c>. The
    /// roster is the persisted descendant scan, so a sub-agent that never persisted a thread has no row.
    /// Returns the existence-hiding 404 only for a thread neither the store nor the pool knows.
    /// </remarks>
    [HttpGet("{threadId}/context")]
    public async Task<IActionResult> GetContext(string threadId, CancellationToken ct = default)
    {
        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        if (!agentPool.HasAgent(threadId) && await store.LoadMetadataAsync(threadId, ct) is null)
        {
            return UnknownThread(threadId);
        }

        IReadOnlyList<SubAgentSummary> descendants;
        try
        {
            descendants = await descendantScanner.ScanAsync(threadId, ct);
        }
        catch (IndexedConversationStore.HierarchyBusyException ex)
        {
            return HierarchyBusy(threadId, ex);
        }
        var agentIdByThread = descendants.ToDictionary(d => d.ThreadId, d => d.AgentId, StringComparer.Ordinal);
        var parentByThread = descendants.ToDictionary(d => d.ThreadId, d => d.ParentThreadId, StringComparer.Ordinal);
        var roster = descendants
            .Select(d => new AgentExecutionRef(
                threadId,
                d.ThreadId,
                d.AgentId,
                ParentAgentId: d.ParentThreadId is null || d.ParentThreadId == threadId
                    ? AgentExecutionRef.RootAgentId
                    : agentIdByThread.GetValueOrDefault(d.ParentThreadId)
                        ?? AgentExecutionRef.AgentIdFromThreadId(d.ParentThreadId),
                d.Kind == SubAgentSummary.WorkflowTabKind
                    ? UsageExecutionKind.WorkflowController
                    : UsageExecutionKind.SubAgent
            ))
            .ToList();

        // Live lookup walks the parent chain: the root loop is pooled, every descendant hangs off its
        // parent's SubAgentManager. Memoised so a deep roster resolves each ancestor once.
        var liveLoops = new Dictionary<string, MultiTurnAgentLoop?>(StringComparer.Ordinal);
        MultiTurnAgentLoop? LiveLoop(string id)
        {
            if (liveLoops.TryGetValue(id, out var known))
            {
                return known;
            }

            MultiTurnAgentLoop? loop = null;
            if (id == threadId)
            {
                loop = agentPool.TryGet(id, out var pooled) ? pooled as MultiTurnAgentLoop : null;
            }
            else if (parentByThread.GetValueOrDefault(id) is { } parentId && parentId != id)
            {
                var manager = LiveLoop(parentId)?.SubAgentManager;
                loop =
                    manager is not null && manager.TryGetAgent(AgentExecutionRef.AgentIdFromThreadId(id), out var child)
                        ? child as MultiTurnAgentLoop
                        : null;
            }

            liveLoops[id] = loop;
            return loop;
        }

        var report = await ConversationContextReport.BuildAsync(
            store,
            threadId,
            roster,
            new ConversationContextReportOptions
            {
                TimeProvider = timeProvider,
                LiveObservation = id => LiveLoop(id)?.LatestContextObservation,
                InFlightAbandonedAfter = ConversationContextReportOptions.InFlightAbandonedAfterFor(
                    compactionOptions ?? new CompactionOptions()
                ),
            },
            ct
        );
        return Ok(report);
    }

    /// <summary>
    /// Returns the conversation's todo board (#583): the task rows the agent and its sub-agents have
    /// written, in tree order, with their nesting, notes and status. Read-only. Returns 404 when the
    /// conversation has no board at all — which is the signal to render NOTHING, not an empty board:
    /// the CLI-backed providers ship their own task tracking and never register these tools.
    /// </summary>
    /// <remarks>
    /// <para>
    /// PRECEDENCE. The live board wins whenever it holds rows; otherwise the persisted projection does.
    /// The asymmetry is deliberate. A live board that is EMPTY carries no information — it is equally
    /// the state of a conversation whose agent has not touched the board yet, one recreated by a
    /// mode/provider swap, and one restored after a restart, all of which get a fresh task tool. A
    /// persisted board carries real rows somebody wrote. Preferring the live board merely because it
    /// exists would blank the panel on every restart, which is the "stale UI is worse than no UI"
    /// failure with the sign flipped.
    /// </para>
    /// <para>
    /// WRITE-THROUGH. A non-empty live board is persisted on the way out, and this read is the only
    /// writer PR 1 has — the change-driven, debounced save arrives with the push frame in PR 2. Empty
    /// live boards are deliberately NOT written: doing so would let a single post-restart read erase
    /// the very projection the paragraph above exists to preserve. A persist failure is logged and
    /// swallowed, never surfaced: the caller asked to READ the board, and it is in hand.
    /// </para>
    /// </remarks>
    [HttpGet("{threadId}/todos")]
    public async Task<IActionResult> GetTodos(string threadId, CancellationToken ct = default)
    {
        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        var live = agentPool.GetTodoBoard(threadId)?.GetTodoBoardSnapshot(threadId);
        if (live is { IsEmpty: false })
        {
            try
            {
                await ConversationTodoProjection.SaveAsync(store, live, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Failed to persist the todo board for thread {ThreadId}; returning the live board anyway",
                    threadId
                );
            }

            return Ok(live);
        }

        var persisted = await ConversationTodoProjection.LoadAsync(store, threadId, ct);
        return persisted is null ? NotFound() : Ok(persisted);
    }

    /// <summary>
    /// Reports whether a conversation currently has an in-flight run. A client returning to a
    /// conversation (switch-back or refresh) calls this after loading persisted history; when
    /// <see cref="ConversationRunState.IsInProgress"/> is true it re-opens the WebSocket to resume
    /// the live stream (the pooled agent keeps running after the client disconnects). The signal is
    /// in-memory run state, not persisted metadata, so it reflects the actual live run.
    /// </summary>
    [HttpGet("{threadId}/run-state")]
    public async Task<IActionResult> GetRunState(string threadId, CancellationToken ct = default)
    {
        // Whether a conversation is streaming right now is a fact ABOUT that conversation, so it is
        // gated like any other read. Left open it is a liveness oracle: poll another tenant's ids
        // and learn which of them are real and busy.
        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        var runState = agentPool.GetRunStateInfo(threadId);
        return Ok(
            new ConversationRunState
            {
                ThreadId = threadId,
                IsInProgress = runState.IsInProgress,
                CurrentRunId = runState.CurrentRunId,
            }
        );
    }

    /// <summary>
    /// Read-only presentation listing of the sub-agents a conversation's parent agent has spawned.
    /// The Vue client polls this to render a conversation's children; it never spawns, sends to,
    /// stops, or otherwise mutates a sub-agent (WI #194).
    /// <para>
    /// The roster is the UNION of the live <c>SubAgentManager.ListAgents()</c> snapshot and the
    /// children reconstructed from persisted metadata (<see cref="SubAgentProvenance"/>), keyed by
    /// agent id with the live entry winning — it carries real lifecycle status and the manager is the
    /// authority while it exists. The persisted half is what makes a shared link to a FINISHED
    /// conversation work: the manager's parent→child mapping is in-memory only, so once the run ends
    /// and the parent leaves the agent pool (or the host restarts) the children's transcripts are
    /// still on disk but nothing else says whose children they are. It also covers a parent the pool
    /// re-created on demand, whose fresh manager has an empty registry.
    /// </para>
    /// Returns 404 only when the thread is unknown everywhere — not in the pool, no persisted
    /// metadata, and no persisted children.
    /// <para>
    /// <paramref name="recursive"/> switches to an entirely different, VERSIONED contract
    /// (<see cref="SubAgentTreeResponse"/>): the full persisted descendant graph reachable from
    /// <paramref name="threadId"/> (children, grandchildren, ...), not just direct children, and not
    /// unioned with live state (no nested live Agent delegation exists to union with — see
    /// <see cref="BuildDescendantTreeAsync"/>). The plain array shape above is unchanged when this
    /// is omitted/false, so existing callers of the flat endpoint are unaffected.
    /// </para>
    /// </summary>
    [HttpGet("{threadId}/subagents")]
    public async Task<IActionResult> ListSubAgents(
        string threadId,
        bool recursive = false,
        string? viewer = null,
        CancellationToken ct = default
    )
    {
        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        try
        {
            if (recursive)
            {
                return await BuildDescendantTreeAsync(threadId, ct);
            }

            var (rows, isKnown, _) = await _hierarchy.BuildAsync(threadId, viewer, ct);
            return isKnown ? Ok(rows.ToArray()) : UnknownThread(threadId);
        }
        catch (IndexedConversationStore.HierarchyBusyException ex)
        {
            return HierarchyBusy(threadId, ex);
        }
    }

    private ObjectResult HierarchyBusy(string rootThreadId, IndexedConversationStore.HierarchyBusyException ex)
    {
        logger.LogInformation(
            "Hierarchy discovery busy for {RootThreadId}: {BusyReason}, pending {PendingCount}, attempts {Attempts}, "
                + "snapshot epoch {SnapshotEpoch}, current epoch {CurrentEpoch}",
            rootThreadId,
            ex.Reason,
            ex.PendingCount,
            ex.Attempts,
            ex.SnapshotEpoch,
            ex.CurrentEpoch
        );
        // The caller is told to retry, and the line above already records why: not an Error request line.
        HostLogging.MarkExpectedRetry(HttpContext);
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = "hierarchy_busy" });
    }

    /// <summary>
    /// Returns one agent's transcript to a reader that the collaboration's transcript policy allows to
    /// see it (#244). Reasoning is never included: an agent's private deliberation is the one part of a
    /// transcript that was addressed to nobody.
    /// </summary>
    /// <remarks>
    /// The decision is <see cref="AgentHierarchyService.ReadTranscriptAsync"/>'s — the same call the
    /// in-agent <c>GetAgentTranscript</c> tool makes — so the HTTP surface cannot be a way around the
    /// policy the tool enforces. A denial returns the content-free
    /// <see cref="TranscriptAccessReasons"/> code and nothing else: the response must not disclose
    /// whether the agent exists, what it is called, or what it is doing. The "no hierarchy at all"
    /// outcomes answer the shared <see cref="AgentTranscriptReasons"/> codes, so the route and the tool
    /// report one vocabulary.
    /// </remarks>
    [HttpGet("{threadId}/agents/{agentId}/transcript")]
    public async Task<IActionResult> GetAgentTranscript(
        string threadId,
        string agentId,
        string? viewer = null,
        CancellationToken ct = default
    )
    {
        // The root conversation is checked FIRST, before the #244 transcript policy: that policy
        // decides which agent inside a hierarchy may read a sibling's words, and answering it at all
        // presumes the caller is entitled to the hierarchy. Reversed, a caller from another tenant
        // would learn the shape of this one's agent tree from the refusal codes alone.
        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        var result = await _hierarchy.ReadTranscriptAsync(threadId, agentId, viewer, ct);
        return result.Outcome switch
        {
            AgentTranscriptOutcome.UnknownThread => UnknownThread(threadId),
            AgentTranscriptOutcome.CollaborationUnavailable => NotFound(
                new
                {
                    error = "Agent collaboration is not enabled.",
                    code = AgentTranscriptReasons.CollaborationUnavailable,
                }
            ),
            AgentTranscriptOutcome.Denied => StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "forbidden", code = result.DenialCode }
            ),
            _ => Ok(result.Messages),
        };
    }

    /// <summary>
    /// True when <paramref name="threadId"/> is known either as a live pooled agent
    /// (<paramref name="agent"/>, already resolved by the caller via <c>agentPool.TryGet</c>) or as
    /// persisted metadata. Shared by the flat and recursive branches of <see cref="ListSubAgents"/>
    /// so both answer the same "does this conversation exist at all" question the same way.
    /// </summary>
    private async Task<bool> IsKnownThreadAsync(string threadId, IMultiTurnAgent? agent, CancellationToken ct) =>
        agent is not null || await store.LoadMetadataAsync(threadId, ct) is not null;

    /// <summary>
    /// Builds the versioned recursive descendant graph (schema v1) for <paramref name="rootThreadId"/>:
    /// one bounded store scan, one in-memory parent→children index built from it, then a visited-set
    /// BFS from the root — all of which now lives in <see cref="ConversationDescendantScanner"/>, which
    /// the transcript writer shares (issue #251). The graph comes from the store, which is what a
    /// restarted host or a finished run still has; <see cref="ReconcileWithLiveState"/> then corrects the
    /// statuses that only live state can disprove. No live <c>SubAgentManager</c> union adds nodes. The
    /// root itself is never emitted as a node, only its descendants.
    /// </summary>
    /// <remarks>
    /// Calls the UNCACHED <see cref="ConversationDescendantScanner.ScanAsync"/>, not the cached
    /// <c>GetOrScanAsync</c>: this endpoint observes no agent activity of its own, so it has nothing to
    /// refresh a cached graph with, and serving a remembered answer here would silently change the
    /// route's contract from "what the store says now" to "what it said at some earlier poll".
    /// </remarks>
    private async Task<IActionResult> BuildDescendantTreeAsync(string rootThreadId, CancellationToken ct)
    {
        var ordered = await descendantScanner.ScanAsync(rootThreadId, ct);

        if (ordered.Count == 0)
        {
            agentPool.TryGet(rootThreadId, out var agent);
            if (!await IsKnownThreadAsync(rootThreadId, agent, ct))
            {
                return UnknownThread(rootThreadId);
            }
        }

        return Ok(new SubAgentTreeResponse(SchemaVersion: 1, Nodes: ReconcileWithLiveState(rootThreadId, ordered)));
    }

    /// <summary>
    /// Reports a persisted node that no live in-memory state accounts for as retained
    /// (<see cref="SubAgentSummary.AsRetained"/>), as the flat listing does in
    /// <see cref="AgentHierarchyService.BuildAsync"/>. A child still in flight when its host was killed is
    /// left on disk saying <c>running</c>, and without this the tree republished it forever: every reader
    /// waiting for the tree to settle waited forever (2026-10-23: eight review slots held for hours after a
    /// forced host restart).
    /// </summary>
    /// <remarks>
    /// Liveness is decided by presence alone, never by how old a row looks. With no pooled root nothing in
    /// the tree can be running here. A pooled loop holds the sub-agents it spawned in its
    /// <see cref="SubAgentManager"/>, with or without collaboration, so a direct sub-agent child it does not
    /// hold is retained, and so is everything under it: a child's own sub-agents ran in that child's loop,
    /// which is gone. Anything else keeps its persisted status: a row under a held child, or a root whose
    /// live state this endpoint cannot see into.
    /// </remarks>
    private IReadOnlyList<SubAgentSummary> ReconcileWithLiveState(
        string rootThreadId,
        IReadOnlyList<SubAgentSummary> nodes
    )
    {
        if (!agentPool.TryGet(rootThreadId, out var agent) || agent is null)
        {
            return [.. nodes.Select(node => node.AsRetained())];
        }

        if (agent is not MultiTurnAgentLoop { SubAgentManager: { } manager })
        {
            return nodes;
        }

        var liveChildThreads = manager.ListAgents().Select(child => child.ThreadId).ToHashSet(StringComparer.Ordinal);
        // The scan is breadth-first, so a parent's verdict is known before its children are reached.
        var deadThreads = new HashSet<string>(StringComparer.Ordinal);
        var reconciled = new List<SubAgentSummary>(nodes.Count);
        foreach (var node in nodes)
        {
            var dead =
                node.ParentThreadId == rootThreadId
                    ? node.Kind == SubAgentSummary.SubAgentTabKind && !liveChildThreads.Contains(node.ThreadId)
                    : node.ParentThreadId is { } parent && deadThreads.Contains(parent);
            if (dead)
            {
                _ = deadThreads.Add(node.ThreadId);
            }

            reconciled.Add(dead ? node.AsRetained() : node);
        }

        return reconciled;
    }

    [HttpGet("capabilities")]
    public IActionResult GetCapabilities(
        [FromServices] IPricingResolver? pricingResolver = null,
        [FromServices] IConfiguration? configuration = null
    ) =>
        Ok(
            new ConversationCapabilitiesResponse
            {
                SchemaVersion = 1,
                MessageIdempotency = store is IInputAcceptanceStore,
                SpawnSuppression = true,
                RootReasoningEffort = true,
                ResponsesCacheWritePricing =
                    HasResponsesCacheWritePricing(pricingResolver, "gpt-6.2-sol")
                    && HasResponsesCacheWritePricing(pricingResolver, "gpt-6.2-astra"),
                ModelFallbackSourceProviders = configuration is null
                    ? []
                    : global::Program.GetModelFallbackSourcesWithAvailableTargets(configuration, providerRegistry),
                // Reported, not asserted. The registry trips this to false the first time the gateway
                // answers that it has no session-env route (a pre-0.1.11 image), which is exactly the
                // deployment where a client that offered env editors would collect variables the
                // gateway will never apply. Hardcoding true made SessionEnvSupported dead code and
                // made the capability a claim about the build rather than about the running gateway.
                SandboxEnv = sandboxSessionRegistry?.SessionEnvSupported ?? false,
                ManualCompaction = ManualCompactionConfigured,
                ConversationWorkingDirectory = sandboxSessionRegistry is not null,
                DedicatedSandbox = sandboxSessionRegistry is not null,
            }
        );

    private static bool HasResponsesCacheWritePricing(IPricingResolver? pricingResolver, string model) =>
        pricingResolver?.Resolve(model)
            is {
                CacheAccounting: CacheAccounting.SubsetOfInput,
                ResponsesCacheWrite30mPerMillion: not null,
                ResponsesCacheWrite12hPerMillion: not null,
                UnobservedCacheWritesFromInputTokens: > 0,
            };

    /// <summary>
    /// True when some route can run in Compact mode and the kill switch is off. A per-agent refusal still
    /// decides each request; this only keeps a host with compaction off from building an agent to say so.
    /// </summary>
    private bool ManualCompactionConfigured =>
        compactionOptions is { } options
        && !options.IsKilled()
        && (
            options.Mode == CompactionMode.Compact
            || (options.ModeByRoute?.Values.Any(mode => mode == CompactionMode.Compact) ?? false)
        );

    /// <summary>
    /// Asks the conversation's agent to compact its context now, optionally steered by a focus. Non-blocking:
    /// an idle loop compacts without a model turn, an active run applies it before its next provider call, and
    /// progress arrives as transient <c>compaction_status</c> frames on the conversation's socket.
    /// </summary>
    /// <remarks>
    /// Guarded like <see cref="SendMessage"/>: agent-owned threads are refused, write access is decided before the
    /// unknown-thread 404, and an agent that is not pooled is created the same way. A request the agent will not
    /// take answers 409 with one <see cref="ManualCompactionRefusals"/> reason.
    /// </remarks>
    [HttpPost("{threadId}/compaction")]
    public async Task<IActionResult> RequestCompaction(
        string threadId,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
            ManualCompactionRequest? request,
        CancellationToken ct = default
    )
    {
        if (SubAgentSummary.IsAgentOwnedThreadId(threadId))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "forbidden", code = AgentOwnedThreadWriteCode }
            );
        }

        var metadata = await store.LoadMetadataAsync(threadId, ct);

        // Before the null-metadata 404, for the same equal-work reason as SendMessage.
        if (Refuse(threadId, await authorizer.AuthorizeAsync(threadId, metadata, AccessAction.Write, ct)) is { } denied)
        {
            return denied;
        }

        if (metadata == null || ConversationLineage.IsDeleted(metadata))
        {
            return UnknownThread(threadId);
        }

        if (!ManualCompactionConfigured)
        {
            return CompactionRefused(threadId, ManualCompactionRefusals.CompactionOff);
        }

        var resolved = await ResolveCurrentAgentAsync(threadId, metadata, "RequestCompaction", ct);
        if (resolved.Agent is not { } agent)
        {
            return resolved.Refusal!;
        }

        // A provider-hosted loop (Claude, Codex, Copilot) keeps the history on the provider's side, so the harness
        // has nothing it may cut; any other agent type has no compaction runtime at all.
        var result = agent switch
        {
            IManualCompactionAgent compacting => await compacting.RequestCompactionAsync(request?.Focus, ct),
            MultiTurnAgentBase => ManualCompactionResult.Refused(ManualCompactionRefusals.ProviderOwnedSession),
            _ => ManualCompactionResult.Refused(ManualCompactionRefusals.CompactionOff),
        };

        if (!result.Accepted)
        {
            return CompactionRefused(threadId, result.RefusalReason!);
        }

        logger.LogInformation(
            "Manual compaction {RequestId} accepted for thread {ThreadId} with status {Status}",
            result.RequestId,
            threadId,
            result.Status
        );
        return StatusCode(
            StatusCodes.Status202Accepted,
            new ManualCompactionResponse { RequestId = result.RequestId!, Status = result.Status! }
        );
    }

    private ConflictObjectResult CompactionRefused(string threadId, string reason)
    {
        logger.LogInformation("Manual compaction refused for thread {ThreadId}: {Reason}", threadId, reason);
        return Conflict(new ManualCompactionRefusalResponse { Reason = reason });
    }

    /// <summary>
    /// Freezes a conversation we own: the loop finishes its in-flight turn (capturing tool results) then
    /// stops advancing until unfrozen, making it quiescent so a held resource (e.g. a review slot) can be
    /// reclaimed. Guarded exactly like <see cref="RequestCompaction"/> (agent-owned threads refused, write
    /// access decided before the unknown-thread 404). Idempotent.
    /// </summary>
    [HttpPost("{threadId}/freeze")]
    public Task<IActionResult> Freeze(string threadId, CancellationToken ct = default) =>
        SetFrozenAsync(threadId, frozen: true, ct);

    /// <summary>Resumes a conversation frozen by <see cref="Freeze"/>. Idempotent; a no-op if not frozen.</summary>
    [HttpPost("{threadId}/unfreeze")]
    public Task<IActionResult> Unfreeze(string threadId, CancellationToken ct = default) =>
        SetFrozenAsync(threadId, frozen: false, ct);

    private async Task<IActionResult> SetFrozenAsync(string threadId, bool frozen, CancellationToken ct)
    {
        var operation = frozen ? "Freeze" : "Unfreeze";

        if (SubAgentSummary.IsAgentOwnedThreadId(threadId))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "forbidden", code = AgentOwnedThreadWriteCode }
            );
        }

        var metadata = await store.LoadMetadataAsync(threadId, ct);

        if (Refuse(threadId, await authorizer.AuthorizeAsync(threadId, metadata, AccessAction.Write, ct)) is { } denied)
        {
            return denied;
        }

        if (metadata == null)
        {
            return UnknownThread(threadId);
        }

        var resolved = await ResolveCurrentAgentAsync(threadId, metadata, operation, ct);
        if (resolved.Agent is not { } agent)
        {
            return resolved.Refusal!;
        }

        if (agent is not IFreezableAgent freezable)
        {
            return StatusCode(StatusCodes.Status409Conflict, new { error = "not_freezable", threadId });
        }

        if (frozen)
        {
            freezable.Freeze();
        }
        else
        {
            freezable.Unfreeze();
        }

        logger.LogInformation("Conversation {ThreadId} {Operation} via API", threadId, operation);
        return StatusCode(StatusCodes.Status202Accepted, new { threadId, frozen = freezable.IsFrozen });
    }

    /// <summary>
    /// Test seam only (<see langword="null"/> in production, one null check per agent resolution): awaited by the
    /// resolution <see cref="ResolveCurrentAgentAsync"/> starts, before its first step. A test holds it until the
    /// request has returned, so a resolution that outlives its request runs after the request's cleanup every time
    /// instead of when the scheduler happens to start it late.
    /// </summary>
    internal Func<Task>? AgentResolutionStartGate { get; set; }

    /// <summary>
    /// Resolves the conversation's mode and returns its current pooled agent, creating it when it is not pooled and
    /// refreshing it when its sandbox session was replaced. Returns the response to send instead when it cannot.
    /// </summary>
    /// <param name="threadId">The conversation, already authorized for write and known to exist.</param>
    /// <param name="metadata">The conversation's row.</param>
    /// <param name="operation">The route asking, for log lines.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<(IMultiTurnAgent? Agent, IActionResult? Refusal)> ResolveCurrentAgentAsync(
        string threadId,
        ThreadMetadata metadata,
        string operation,
        CancellationToken ct
    )
    {
        var persistedModeId =
            metadata.Properties?.TryGetValue(MultiTurnAgentPool.ModePropertyKey, out var modeObj) == true
                ? modeObj?.ToString()
                : null;
        var mode =
            await modeStore.GetModeAsync(persistedModeId ?? SystemChatModes.DefaultModeId, ct)
            ?? await modeStore.GetModeAsync(SystemChatModes.DefaultModeId, ct);
        if (mode == null)
        {
            return (
                null,
                StatusCode(
                    StatusCodes.Status500InternalServerError,
                    new { error = "Could not resolve the conversation's mode.", threadId }
                )
            );
        }

        // HttpContext is null when an action is invoked directly (outside the MVC pipeline, e.g. a
        // unit test constructing the controller without wiring ControllerContext) — treat that the
        // same as "no caller credential" rather than dereferencing a null Request.
        var callerCredential = TryBuildCallerCredential(HttpContext?.Request?.Headers);
        var callerUserId = CallerUserId;

        // One deadline over the wait for the agent, starting here. A cold build makes several gateway calls,
        // each bounded only by the registry's per-call budget, so their sum can outlast the caller's own HTTP
        // timeout, and then it never sees the 503 it retries on. See AgentResolutionBudget.
        //
        // Neither source is disposed when this method returns: the resolution below can outlive the request
        // and observes the linked token, so both are disposed only once it has ended. The token is read here,
        // never inside the resolution, because reading it off a disposed source throws.
        var deadline = new CancellationTokenSource(AgentResolutionBudget, timeProvider);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;

        // Every step this turn waits on (handoff, build, refresh, env reconcile) runs as ONE task off the
        // request, and only the WAIT for it is bounded: several steps block on the pool's per-thread lock or
        // run the synchronous agent factory, and neither takes a token. A fault before the deadline is
        // rethrown below unchanged and reaches the catches there. Past the deadline a build already started
        // carries on and pools the agent for the retry; the resolution releases, builds and rebuilds nothing
        // more.
        var startGate = AgentResolutionStartGate;
        var resolution = Task.Run(async () =>
        {
            if (startGate is not null)
            {
                await startGate();
            }

            return await ResolveAgentOffRequestAsync(threadId, mode, operation, callerCredential, callerUserId, token);
        });
        _ = resolution.ContinueWith(
            static (_, sources) =>
            {
                foreach (var source in (CancellationTokenSource[])sources!)
                {
                    source.Dispose();
                }
            },
            new[] { linked, deadline },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default
        );

        try
        {
            MultiTurnAgentPool.AgentRefreshResult refresh;
            try
            {
                refresh = await resolution.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                // Abandoned, by the deadline or by a request abort: a later fault is logged, not left unobserved.
                ObserveAbandonedResolution(resolution, threadId, operation);
                throw;
            }

            if (refresh.Status == MultiTurnAgentPool.AgentRefreshStatus.RefreshDeferred)
            {
                // RefreshDeferred means the pooled entry has an ACTIVE run, so the refresh could not
                // swap it: EnsureCurrentAgentAsync hands back that same old agent, still bound to the
                // superseded session. Dispatching on it would queue this request into a session the
                // migration's retirement grace is about to destroy. The WebSocket path can tell an
                // already-connected client to stand by (it emits this same
                // "sandbox_session_refresh_deferred" name); REST is one-shot, so it answers with the
                // 503 its sibling transient failures below use. Retrying after the active run ends
                // takes the normal refresh path.
                logger.LogWarning(
                    "{Operation} for thread {ThreadId} deferred: sandbox session refresh is blocked by an active run",
                    operation,
                    threadId
                );
                return (
                    null,
                    StatusCode(
                        StatusCodes.Status503ServiceUnavailable,
                        new
                        {
                            error = "sandbox_session_refresh_deferred",
                            code = "sandbox_session_refresh_deferred",
                            detail = "The conversation's sandbox session is being replaced and its current run must finish first. Retry shortly.",
                            threadId,
                        }
                    )
                );
            }

            return (refresh.Agent, null);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Only OUR deadline: a real request abort (ct) still propagates as before, and so does a
            // cancellation that is neither.
            logger.LogWarning(
                "{Operation} for thread {ThreadId} stopped waiting for its agent after {Budget}; an agent build "
                    + "already under way carries on",
                operation,
                threadId,
                AgentResolutionBudget
            );
            return (
                null,
                StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new
                    {
                        error = "sandbox_unavailable",
                        code = "sandbox_unavailable",
                        detail = $"The conversation's agent was not ready within {AgentResolutionBudget.TotalSeconds:0}s. "
                            + "Retry shortly: an agent build already under way carries on without this request.",
                        threadId,
                    }
                )
            );
        }
        catch (ProviderUnavailableException ex)
        {
            logger.LogWarning(
                ex,
                "{Operation} for thread {ThreadId} failed: provider {ProviderId} unavailable",
                operation,
                threadId,
                ex.ProviderId
            );
            return (
                null,
                StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new
                    {
                        error = "provider_unavailable",
                        code = "provider_unavailable",
                        providerId = ex.ProviderId,
                        detail = ex.Message,
                        threadId,
                    }
                )
            );
        }
        catch (SandboxSessionUnavailableException ex)
        {
            logger.LogWarning(
                ex,
                "{Operation} for thread {ThreadId} failed: sandbox unavailable (gateway status {StatusCode})",
                operation,
                threadId,
                ex.StatusCode
            );
            return (
                null,
                StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new
                    {
                        error = "sandbox_unavailable",
                        code = "sandbox_unavailable",
                        detail = ex.Message,
                        threadId,
                    }
                )
            );
        }
        catch (SandboxCredentialConflictException ex)
        {
            return (null, CallerCredentialConflict(threadId, operation, ex));
        }
        catch (PrincipalConflictException ex)
        {
            return (null, PrincipalConflict(threadId, operation, ex));
        }
        catch (ConversationAdmissionClosedException)
        {
            return (null, DeleteInProgress(threadId, operation));
        }
        catch (DedicatedSandboxModeUnsupportedException ex)
        {
            return (null, DedicatedModeConflict(threadId, operation, ex));
        }
    }

    /// <summary>
    /// The steps <see cref="ResolveCurrentAgentAsync"/> waits on, run off the request under its deadline. Reads
    /// nothing from <see cref="ControllerBase.HttpContext"/> or the authorizer: the caller captured both before it
    /// started, because a resolution abandoned at the deadline can outlive its request.
    /// </summary>
    /// <param name="threadId">The conversation, already authorized for write and known to exist.</param>
    /// <param name="mode">The conversation's resolved mode.</param>
    /// <param name="operation">The route asking, for log lines.</param>
    /// <param name="callerCredential">This request's sandbox credential, or null.</param>
    /// <param name="callerUserId">This request's effective user, or null.</param>
    /// <param name="ct">The deadline linked with the request abort.</param>
    private async Task<MultiTurnAgentPool.AgentRefreshResult> ResolveAgentOffRequestAsync(
        string threadId,
        ChatMode mode,
        string operation,
        SandboxCredential? callerCredential,
        string? callerUserId,
        CancellationToken ct
    )
    {
        // AFTER the authorization the caller did, never before - see the helper's remarks. It can refuse a
        // cross-app handoff with the same caller_credential_conflict the pool raises below. It reads the
        // pool's per-thread lock, which a build still running for an earlier request holds, so the token goes
        // with it: past the deadline it must not take the owner's idle agent away, since nothing replaces it.
        await ReleaseAgentBoundToAnotherUserAsync(threadId, operation, callerCredential, callerUserId, ct);

        // Synchronous, and runs the agent factory, which takes no token. The token is checked only before a
        // build would START (under the pool's lock), so a request that gave up while queued behind another
        // build never starts one of its own; a build that has started always finishes and pools its agent.
        _ = agentPool.GetOrCreateAgent(
            threadId,
            mode,
            requestedProviderId: null,
            requestResponseDumpFileName: null,
            callerCredential: callerCredential,
            ownerUserId: callerUserId,
            abandonedBeforeCreate: ct
        );

        // A pooled agent can outlive the sandbox session it was bound to — a workspace
        // plugin-selection change replaces the session underneath it. GetOrCreateAgent returns
        // whatever is pooled, session-liveness unexamined, so dispatching straight off it would
        // send this turn into a destroyed session. The WebSocket setup path solves this by
        // DISCARDING the GetOrCreateAgent result and taking the agent off the refresh instead
        // (ChatWebSocketManager, connection setup); REST/S2S is the same one-shot situation and
        // gets the same treatment, so both entry points agree on what "current" means.
        //
        // callerCredential must be threaded through even though the WebSocket call omits it:
        // that path never passes a credential to GetOrCreateAgent, so its entries hold none and
        // the default null matches. Here the entry is created WITH this caller's credential, so
        // omitting it would compare a non-null app id against null and raise a bogus
        // SandboxCredentialConflictException against the very caller that owns the thread.
        var refresh = await agentPool.EnsureCurrentAgentAsync(
            threadId,
            callerCredential,
            ct,
            ownerUserId: callerUserId
        );
        if (refresh.Status == MultiTurnAgentPool.AgentRefreshStatus.RefreshDeferred)
        {
            return refresh;
        }

        // Reconcile this conversation's sandbox env before the turn is dispatched. The agent is
        // pooled and had its env applied when it was BUILT; a sibling conversation sharing this
        // workspace's session may have replaced that env since. Null only in tests that construct
        // this controller without the applier. See SandboxEnvApplier.ApplyForActivationAsync.
        if (envApplier is not null)
        {
            await envApplier.ApplyForActivationAsync(threadId, ct);
        }

        return refresh;
    }

    /// <summary>
    /// Watches an agent resolution no request is waiting for any more. A fault is logged as a warning with its
    /// exception, so it is neither unobserved nor silent. Any other end (completed, or cancelled because the
    /// request had already given up) is logged at debug: a completed build pooled the agent the retry will use.
    /// </summary>
    private void ObserveAbandonedResolution(Task resolution, string threadId, string operation) =>
        _ = resolution.ContinueWith(
            ended =>
            {
                if (ended.Exception is { } fault)
                {
                    logger.LogWarning(
                        fault.InnerExceptions.Count == 1 ? fault.InnerExceptions[0] : fault,
                        "{Operation} for thread {ThreadId}: the agent resolution it stopped waiting for failed",
                        operation,
                        threadId
                    );
                    return;
                }

                logger.LogDebug(
                    "{Operation} for thread {ThreadId}: the agent resolution it stopped waiting for ended {Status}",
                    operation,
                    threadId,
                    ended.Status
                );
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

    /// <summary>
    /// Answers the agent factory's refusal to build a dedicated thread in a mode that serves Mini Apps. Provision, mode
    /// switch and a release that moves the directory refuse such a mode up front. No route refuses the rest: a fork
    /// copies its source's mode, a stored mode can gain the tool after a thread took it, and a stop-only release
    /// checks no mode. The factory refuses those builds. A conflict with the thread's state, not a bad request.
    /// </summary>
    private ObjectResult DedicatedModeConflict(
        string threadId,
        string operation,
        DedicatedSandboxModeUnsupportedException ex
    )
    {
        logger.LogWarning(
            ex,
            "{Operation} for thread {ThreadId} refused: its mode is not allowed in a dedicated sandbox",
            operation,
            threadId
        );
        return Conflict(
            new
            {
                error = ConversationDedicatedSandbox.ModeUnsupportedCode,
                code = ConversationDedicatedSandbox.ModeUnsupportedCode,
                detail = ex.Message,
                threadId,
            }
        );
    }

    /// <summary>
    /// Queues a message onto a previously-provisioned thread. Non-blocking: returns as soon as the
    /// input is durably recorded as accepted, before it is necessarily drained into a run — callers
    /// poll <see cref="GetStatus"/> by the returned <c>inputId</c> to learn when/how it resolved.
    /// </summary>
    /// <remarks>
    /// Agent-owned threads (<c>subagent-*</c>/<c>workflow-*</c>) are refused outright. Nothing may speak
    /// into an agent's thread through this route: doing so would put words in another agent's transcript
    /// and, because the pool creates an agent for whatever thread id it is handed, would spin up a
    /// top-level agent bound to that transcript. The client never posts here either — a focused
    /// sub-agent's input goes over <c>/ws/subagent</c> to the manager that owns it.
    /// </remarks>
    [HttpPost("{threadId}/messages")]
    public async Task<IActionResult> SendMessage(
        string threadId,
        [FromBody] SendMessageRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        if (SubAgentSummary.IsAgentOwnedThreadId(threadId))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "forbidden", code = AgentOwnedThreadWriteCode }
            );
        }

        // A key that cannot be turned into a durable, unambiguous id is refused rather than read as
        // "absent": absent means "no protection asked for", but a caller that SENT a key is asking for a
        // guarantee, and treating its unusable key as absent would hand it an acknowledged-but-unprotected
        // send — the one outcome the acknowledgement exists to rule out.
        if (request.IdempotencyKey is not null && !IsUsableIdempotencyKey(request.IdempotencyKey))
        {
            return BadRequest(
                new
                {
                    error = "invalid_idempotency_key",
                    code = "invalid_idempotency_key",
                    detail = "IdempotencyKey, when supplied, must be a non-blank identifier of at most "
                        + $"{MaxIdempotencyKeyLength} characters and must not contain control characters.",
                    threadId,
                }
            );
        }

        var metadata = await store.LoadMetadataAsync(threadId, ct);

        // Authorize BEFORE the null-metadata 404: the authorizer runs its equalising grant lookup for a
        // never-minted thread exactly as for a forbidden cross-tenant one, so short-circuiting the missing
        // case here would make a missing thread cost zero look-ups and a forbidden one cost one - a
        // work-shape existence oracle (#389) even with byte-identical 404 bodies.
        if (Refuse(threadId, await authorizer.AuthorizeAsync(threadId, metadata, AccessAction.Write, ct)) is { } denied)
        {
            return denied;
        }

        // Reachable only with enforcement OFF (an allowed decision over null metadata): still unknown.
        // A deleted original its forks still read is unknown too.
        if (metadata == null || ConversationLineage.IsDeleted(metadata))
        {
            return UnknownThread(threadId);
        }

        var resolved = await ResolveCurrentAgentAsync(threadId, metadata, "SendMessage", ct);
        if (resolved.Agent is not { } agent)
        {
            return resolved.Refusal!;
        }

        var userMessage = new TextMessage { Role = Role.User, Text = request.Text };

        // Per-turn spawn suppression is a GUARANTEE, so it fails closed BEFORE anything is queued: the agent
        // must both declare ISpawnSuppressingAgent and report that it enforces the flag. Declaring the
        // interface alone only proves the input can carry the flag — an implementation can satisfy the
        // signature and ignore it, and by the time an unconfirmed receipt said so the message would already
        // be in the run's channel with nothing suppressed.
        if (request.SuppressSubAgentSpawning && agent is not ISpawnSuppressingAgent { EnforcesSpawnSuppression: true })
        {
            logger.LogWarning(
                "SendMessage for thread {ThreadId} rejected: agent {AgentType} cannot enforce per-turn sub-agent spawn suppression",
                threadId,
                agent.GetType().Name
            );
            return BadRequest(
                new
                {
                    error = "spawn_suppression_unsupported",
                    code = "spawn_suppression_unsupported",
                    detail = "This conversation's agent cannot suppress sub-agent spawning for a single turn, so the "
                        + "requested guarantee cannot be made.",
                    threadId,
                }
            );
        }

        // An idempotent send is identified by the caller's key TOGETHER WITH the options that change what the
        // turn does, and the resulting id is ADMITTED durably before anything is queued — so a repeat can be
        // answered from the record of what this host actually granted. That is the recovery a caller needs
        // when it never saw the first response (socket reset, or a process that died between acceptance and
        // the answer): it gets the input the host already took, instead of queueing a second minutes-long,
        // sub-agent-fanning turn onto the same conversation.
        var acceptances = store as IInputAcceptanceStore;
        if (request.IdempotencyKey is not null && acceptances is null)
        {
            // Refused BEFORE the enqueue, because the alternative is queueing the turn and then telling the
            // caller its key was not honored — by which point the duplicate this endpoint exists to prevent
            // has already been created. Without an admission store there is nowhere to record the grant, so
            // the guarantee cannot be made at all.
            logger.LogWarning(
                "SendMessage for thread {ThreadId} rejected: store {StoreType} cannot durably admit an "
                    + "input id, so an idempotency key cannot be honored",
                threadId,
                store.GetType().Name
            );
            return BadRequest(
                new
                {
                    error = "idempotency_unsupported",
                    code = "idempotency_unsupported",
                    detail = "This host cannot durably record accepted inputs, so it cannot promise that a repeated "
                        + "IdempotencyKey will not queue a second turn.",
                    threadId,
                }
            );
        }

        var idempotent = request.IdempotencyKey is not null;

        // The admission describes what this send is asking to be granted. Every response below — fresh,
        // reconciled, or downgraded — is a projection of one of these, so the answer a caller gets first and
        // the answer it gets on a retry are shaped by the same fact and cannot drift apart.
        var admission = new InputAcceptance(
            threadId,
            idempotent
                ? DeriveIdempotentInputId(request.IdempotencyKey!, request.SuppressSubAgentSpawning)
                : ServerMintedInputIdPrefix + Guid.NewGuid().ToString("N"),
            timeProvider.GetUtcNow(),
            InputAcceptanceState.Pending,
            SpawningSuppressed: request.SuppressSubAgentSpawning,
            IdempotencyHonored: idempotent,
            ReservationId: Guid.NewGuid()
        );

        if (idempotent && await TryReconcileAdmissionAsync(acceptances!, admission, ct) is { } reconciled)
        {
            return reconciled;
        }

        // A null return means the input channel is full — TrySendAsync guarantees no accepted-input
        // record survives in that case. A thrown exception (durable-store write failure) is left to
        // propagate to a 500, per the REST contract (no inputId returned either way). Either way the
        // admission taken above has to go back, or the id stays claimed by work that never ran and every
        // later retry of it reconciles to a turn that does not exist.
        // No pool ledger call here. The agent records its own accept from the place the receipt id is
        // minted (#434), and since #442 the pool refuses to pool an agent that cannot - so a second,
        // synchronous record on this one transport would be a duplicate of a fact the agent already
        // reports, kept in a list of call sites that has to stay complete. That list is what #434
        // removed the need for. The rollbacks below are still needed for the ADMISSION, which is this
        // controller's own and which nothing else withdraws.
        SendReceipt? receipt;
        try
        {
            receipt = agent is ISpawnSuppressingAgent suppressing
                ? await suppressing.TrySendAsync(
                    new UserInput(
                        [userMessage],
                        admission.InputId,
                        ParentRunId: null,
                        SuppressSubAgentSpawning: request.SuppressSubAgentSpawning
                    ),
                    ct
                )
                : await agent.TrySendAsync([userMessage], inputId: admission.InputId, parentRunId: null, ct);
        }
        catch (InputAcceptanceRefusedException ex)
        {
            // The conversation's agent was replaced (a mode or provider switch, or a handoff) while
            // this send was reporting its accept, so the agent resolved above is no longer the one the
            // pool holds. Nothing was queued and nothing recorded. Answered as a retryable 503 rather
            // than the 500 a bare throw would produce: the caller's request was well-formed, the
            // deployment is healthy, and repeating it resolves a fresh agent and succeeds.
            logger.LogWarning(
                ex,
                "SendMessage for thread {ThreadId} raced an agent replacement; nothing was queued",
                threadId
            );
            if (idempotent)
            {
                await ReleaseAdmissionAsync(acceptances!, admission);
            }

            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "agent_replaced",
                    code = "agent_replaced",
                    threadId,
                }
            );
        }
        catch (TranscriptStoreUnresponsiveException ex)
        {
            // The agent refuses new input while the conversation store is not saving its transcript (#1038).
            // Nothing was queued, recorded or announced, and no saved row was lost. A 503 like the two above,
            // under its own code: unlike them, retrying at once will not help, only once the store has caught
            // up, and the agent accepts input again by itself when it has. The agent logs the episode itself.
            logger.LogWarning(
                "SendMessage for thread {ThreadId} refused: {UnsavedRows} transcript rows are waiting to be saved (limit {Limit})",
                threadId,
                ex.UnsavedRows,
                ex.Limit
            );
            if (idempotent)
            {
                await ReleaseAdmissionAsync(acceptances!, admission);
            }

            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = TranscriptStoreUnresponsiveException.ErrorCode,
                    code = TranscriptStoreUnresponsiveException.ErrorCode,
                    threadId,
                }
            );
        }
        catch
        {
            // The send threw, so nothing is queued. The agent's own rescind withdraws its accept from
            // the pool's ledger; what this has to undo is the admission.
            if (idempotent)
            {
                await ReleaseAdmissionAsync(acceptances!, admission);
            }

            throw;
        }

        if (receipt == null)
        {
            // Queue full: the input was refused. TrySendAsync has already rescinded the accept it
            // reported, so the only thing left to undo here is the admission.
            logger.LogWarning("SendMessage for thread {ThreadId} rejected: input queue full", threadId);
            if (idempotent)
            {
                await ReleaseAdmissionAsync(acceptances!, admission);
            }

            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "queue_full",
                    code = "queue_full",
                    threadId,
                }
            );
        }

        // The capability check got the request this far; the RECEIPT is what says this particular input will
        // actually be enforced. An agent that claims the capability but does not stamp the receipt cannot
        // make this host advertise a guarantee — and the negative is RECORDED, not just returned, so a retry
        // that arrives after the turn has been drained still reads "not suppressed" instead of being told by
        // a rebuilt-from-the-request answer that the guarantee held.
        var guaranteeKept = !request.SuppressSubAgentSpawning || receipt.SpawningSuppressed;
        if (!guaranteeKept)
        {
            logger.LogWarning(
                "SendMessage for thread {ThreadId}: agent {AgentType} accepted the input but did not confirm "
                    + "sub-agent spawn suppression; the response will not claim the guarantee",
                threadId,
                agent.GetType().Name
            );
        }

        var granted = admission with
        {
            State = guaranteeKept ? InputAcceptanceState.Enforced : InputAcceptanceState.Unenforced,
            SpawningSuppressed = receipt.SpawningSuppressed,
        };

        if (idempotent && !await acceptances!.TryRecordOutcomeAsync(granted, ct))
        {
            logger.LogError(
                "Could not record the outcome of input {InputId} on thread {ThreadId}; the turn is queued but "
                    + "a repeat of this idempotency key may not reconcile to it",
                granted.InputId,
                threadId
            );
        }

        return AcceptedAdmission(granted, queued: true);
    }

    /// <summary>
    /// Takes the admission for this send, and returns the response to send INSTEAD of queueing when it turns
    /// out the input was already taken.
    /// <para>
    /// Two distinct "already taken" cases, in the order they can be decided. The reservation settles the
    /// normal one entirely in the store, with no read-then-write window: N simultaneous sends of one key all
    /// attempt it and exactly one is told it won, while every loser is handed the winner's RECORD — which
    /// outlives the drain, so this stays exact long after the turn has started or finished.
    /// </para>
    /// <para>
    /// Winning still isn't proof the input is new: an input admitted by an EARLIER build of this host (or one
    /// whose record was released after its turn was already queued) has no record to lose against. So the
    /// winner confirms against the thread's live accepted/run state before enqueueing, and if the id is
    /// already in flight there it gives the admission back rather than starting a second turn. That answer
    /// claims no suppression: there is no record to back a guarantee with, and inventing one from the request
    /// is exactly the re-derivation this endpoint must not do.
    /// </para>
    /// <para>
    /// Losing is not proof either — only <see cref="InputAcceptanceState.Enforced"/> and
    /// <see cref="InputAcceptanceState.Unenforced"/> are OUTCOMES. A record left
    /// <see cref="InputAcceptanceState.Pending"/> is an undertaking still in progress, and it is exactly what
    /// a host that died between admitting an input and queueing it leaves behind. Answering a retry from one
    /// of those returns "accepted, not queued" for a turn that does not exist and never will — and since the
    /// id is derived from the caller's key, the SAME answer comes back for every later retry, wedging that
    /// key for the whole of the caller's deadline. So a Pending record is resolved rather than reported:
    /// against the thread's live state first, then, only once the input is provably not live and the record
    /// is too old to belong to a send still on its way to the queue, by re-taking it. Until one of those
    /// settles it, a retry is answered 503 <see cref="AdmissionPendingCode"/>: the send still holding the
    /// record may be refused and release it (#1038).
    /// </para>
    /// </summary>
    /// <returns>The reconciled response, or null when this caller may enqueue.</returns>
    private async Task<IActionResult?> TryReconcileAdmissionAsync(
        IInputAcceptanceStore acceptances,
        InputAcceptance admission,
        CancellationToken ct
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await acceptances.TryReserveAcceptanceAsync(admission, ct) is not { } granted)
            {
                return await ConfirmAdmissionAgainstLiveStateAsync(acceptances, admission, ct);
            }

            if (granted.State is not InputAcceptanceState.Pending)
            {
                logger.LogInformation(
                    "SendMessage for thread {ThreadId} reconciled to already-admitted input {InputId} "
                        + "({State}); nothing was queued",
                    admission.ThreadId,
                    admission.InputId,
                    granted.State
                );

                return AcceptedAdmission(granted, queued: false);
            }

            // Live work beats an unsettled record every time: the admitting host got as far as queueing, it
            // just never got to write the outcome. Re-taking the id here would start the turn a second time.
            // A run that names the input proves it was queued. An accepted-input marker alone does not while the
            // admission is young: the agent writes it just before the enqueue and withdraws it when the queue
            // refuses, so for that instant it reads NotStarted for input that never queues, and the grace answer
            // below applies to it. Past the grace it is no longer that instant, and it counts as live.
            var live = await statusResolver.ResolveByInputIdAsync(admission.ThreadId, admission.InputId, ct);
            var withinGrace = timeProvider.GetUtcNow() - granted.AcceptedAt < UnsettledAdmissionGrace;
            if (live is not null && (live.RunId is not null || !withinGrace))
            {
                logger.LogInformation(
                    "SendMessage for thread {ThreadId} reconciled to in-flight input {InputId} whose "
                        + "admission is still unsettled; nothing was queued",
                    admission.ThreadId,
                    admission.InputId
                );

                return AcceptedAdmission(granted, queued: false);
            }

            // Every healthy send looks abandoned for the instant between taking its admission and queueing
            // its input. Only a record that has outlived that handoff may be re-taken. Until then the first
            // send can still be refused (#1038) and give the admission back, so this answer must not claim it
            // was accepted.
            if (withinGrace)
            {
                logger.LogInformation(
                    "SendMessage for thread {ThreadId} found input {InputId} admitted but not queued yet; "
                        + "nothing was queued and the caller is asked to retry",
                    admission.ThreadId,
                    admission.InputId
                );

                return AdmissionPending(admission.ThreadId);
            }

            // Retract it under the ABANDONED reservation's own token. That is a compare-and-set on the
            // record, so of several retries deciding this at once exactly one can succeed — the rest find
            // the id already gone or already re-taken and reconcile to whatever now holds it, which is how
            // recovery avoids becoming the duplicate it exists to prevent.
            if (
                attempt > UnsettledAdmissionRecoveryAttempts
                || !await acceptances.TryReleaseAcceptanceAsync(
                    admission.ThreadId,
                    admission.InputId,
                    granted.ReservationId,
                    ct
                )
            )
            {
                logger.LogInformation(
                    "SendMessage for thread {ThreadId} left the unsettled admission for input {InputId} to "
                        + "the caller that is already recovering it; nothing was queued and the caller is "
                        + "asked to retry",
                    admission.ThreadId,
                    admission.InputId
                );

                return AdmissionPending(admission.ThreadId);
            }

            logger.LogWarning(
                "Input {InputId} on thread {ThreadId} was admitted at {AcceptedAt} and never queued or "
                    + "settled, so this send re-took it rather than leaving the key wedged",
                admission.InputId,
                admission.ThreadId,
                granted.AcceptedAt
            );
        }
    }

    /// <summary>
    /// The check a caller that WON the reservation still owes: an input admitted by an earlier build of this
    /// host is in flight with no record to lose against, so the thread's live state is what settles it.
    /// </summary>
    /// <returns>The reconciled response, or null when this caller may enqueue.</returns>
    private async Task<IActionResult?> ConfirmAdmissionAgainstLiveStateAsync(
        IInputAcceptanceStore acceptances,
        InputAcceptance admission,
        CancellationToken ct
    )
    {
        if (await statusResolver.ResolveByInputIdAsync(admission.ThreadId, admission.InputId, ct) is null)
        {
            return null;
        }

        await ReleaseAdmissionAsync(acceptances, admission);
        logger.LogInformation(
            "SendMessage for thread {ThreadId} reconciled to in-flight input {InputId} that carries no "
                + "admission record; nothing was queued and no suppression is claimed",
            admission.ThreadId,
            admission.InputId
        );

        return AcceptedAdmission(
            admission with
            {
                State = InputAcceptanceState.Unenforced,
                SpawningSuppressed = false,
            },
            queued: false
        );
    }

    /// <summary>
    /// How long an admission may sit unsettled before a retry may conclude its owner is never coming back.
    /// It only has to cover the gap between taking the admission and the input reaching the queue — an
    /// in-process channel write, plus whatever a loaded host adds — so it is generous against that and still
    /// far shorter than any caller's deadline, which is the point: a wedged key must recover on its own long
    /// before the work it names is given up on.
    /// </summary>
    private static readonly TimeSpan UnsettledAdmissionGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many times one send will re-take an abandoned admission before answering from whatever holds the
    /// id. Each pass costs another caller its own attempt, so this bounds a pathological ping-pong; failing
    /// to recover leaves the key as it was, which is a delay rather than a duplicate.
    /// </summary>
    private const int UnsettledAdmissionRecoveryAttempts = 3;

    /// <summary>
    /// The answer to a repeat of a key whose admission is still <see cref="InputAcceptanceState.Pending"/> and
    /// whose input is not live: no receipt says it was queued, and the send holding the admission may yet be
    /// refused or fail and give it back. A retryable 503, like the other refusals of this endpoint, so the caller
    /// repeats the key until the record holds an outcome instead of holding a 202 for an input that never ran.
    /// </summary>
    private ObjectResult AdmissionPending(string threadId) =>
        StatusCode(
            StatusCodes.Status503ServiceUnavailable,
            new
            {
                error = AdmissionPendingCode,
                code = AdmissionPendingCode,
                threadId,
            }
        );

    /// <summary>The error code of <see cref="AdmissionPending"/>.</summary>
    internal const string AdmissionPendingCode = "admission_pending";

    /// <summary>
    /// The one place a <see cref="SendMessageResponse"/> is shaped, so a fresh send and a repeat of the same
    /// key can only ever answer with the same projection of the same record.
    /// </summary>
    private IActionResult AcceptedAdmission(InputAcceptance acceptance, bool queued) =>
        Accepted(
            new SendMessageResponse
            {
                InputId = acceptance.InputId,
                Queued = queued,

                // Only an ENFORCED record proves the guarantee: it is the state an agent's receipt put the
                // record into. Pending carries what a host undertook when it admitted the input, and relaying
                // that would confirm a guarantee out of the request that asked for it; Unenforced is a refusal
                // and already carries false.
                SpawningSuppressed = acceptance.State is InputAcceptanceState.Enforced && acceptance.SpawningSuppressed,
                IdempotencyKeyHonored = acceptance.IdempotencyHonored,
            }
        );

    /// <summary>
    /// Gives back an admission whose send did not survive to become queued work. Best-effort and never
    /// cancellable: the request's token is typically already cancelled on this path, and an admission left
    /// behind is worse than the extra work — it would make every later retry of that key reconcile to a turn
    /// that never ran. The reservation token means this can only ever retract THIS request's admission.
    /// </summary>
    private async Task ReleaseAdmissionAsync(IInputAcceptanceStore acceptances, InputAcceptance admission)
    {
        try
        {
            if (
                !await acceptances.TryReleaseAcceptanceAsync(
                    admission.ThreadId,
                    admission.InputId,
                    admission.ReservationId,
                    CancellationToken.None
                )
            )
            {
                logger.LogWarning(
                    "Admission for input {InputId} on thread {ThreadId} was not retracted: it is no longer "
                        + "this request's to retract, or the store could not get exclusive access to it in time",
                    admission.InputId,
                    admission.ThreadId
                );
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Could not retract the admission for input {InputId} on thread {ThreadId}; a repeat of this "
                    + "idempotency key will reconcile to a turn that was never queued",
                admission.InputId,
                admission.ThreadId
            );
        }
    }

    /// <summary>Longest caller-supplied idempotency key this host will turn into a durable input id.</summary>
    private const int MaxIdempotencyKeyLength = 200;

    /// <summary>
    /// Namespace for an id this HOST minted because no key was supplied. Distinct from
    /// <see cref="IdempotentInputIdPrefix"/> so a server-minted id can never be produced by any caller key.
    /// </summary>
    private const string ServerMintedInputIdPrefix = "srv:";

    /// <summary>Namespace for an id derived from a caller's idempotency key.</summary>
    private const string IdempotentInputIdPrefix = "idem:";

    /// <summary>
    /// A key must be storable and unambiguous as part of an input id. Control characters are rejected
    /// because they survive JSON but not logs, ids and file/db round-trips intact; the length cap bounds
    /// what a caller can push into every accepted-input record and run row.
    /// </summary>
    private static bool IsUsableIdempotencyKey(string idempotencyKey) =>
        !string.IsNullOrWhiteSpace(idempotencyKey)
        && idempotencyKey.Length <= MaxIdempotencyKeyLength
        && !idempotencyKey.Any(char.IsControl);

    /// <summary>
    /// Derives the durable input id an idempotent send is recorded under. The options that change what the
    /// turn DOES are folded in, so a repeat carrying different options is a different operation instead of
    /// silently resolving to the earlier, differently-behaving input.
    /// <para>
    /// The mapping is injective by construction: both variable parts sit at FIXED positions — a one-character
    /// suppression flag immediately after the namespace, then the key as the entire remainder. A suffix
    /// instead of a prefix would not be, because a key may itself end in whatever marker was chosen, letting
    /// two different (key, flag) pairs derive the same id and dedupe against each other.
    /// </para>
    /// </summary>
    private static string DeriveIdempotentInputId(string idempotencyKey, bool suppressSubAgentSpawning) =>
        $"{IdempotentInputIdPrefix}{(suppressSubAgentSpawning ? '1' : '0')}:{idempotencyKey}";

    /// <summary>
    /// Polls a run's resolved status by exactly one of <paramref name="runId"/> or
    /// <paramref name="inputId"/>. See <see cref="ConversationStatusResolver"/> for the 5-state
    /// resolution and the tool-only-run final-response convention.
    /// </summary>
    /// <remarks>
    /// The response carries the run's final answer TEXT, so on an agent-owned thread this route can
    /// disclose exactly what <see cref="GetAgentTranscript"/> is there to gate. It is therefore closed
    /// to machine callers on those threads (see <see cref="RefuseMachineCaller"/>).
    /// </remarks>
    [HttpGet("{threadId}/status")]
    public async Task<IActionResult> GetStatus(
        string threadId,
        string? runId = null,
        string? inputId = null,
        CancellationToken ct = default
    )
    {
        if (RefuseMachineCaller(threadId, AgentOwnedThreadReadCode) is { } refusal)
        {
            return refusal;
        }

        if (string.IsNullOrEmpty(runId) == string.IsNullOrEmpty(inputId))
        {
            return BadRequest(new { error = "Exactly one of 'runId' or 'inputId' must be provided." });
        }

        var metadata = await store.LoadMetadataAsync(threadId, ct);

        // Authorize BEFORE the null-metadata 404: the authorizer runs its equalising grant lookup for a
        // never-minted thread exactly as for a forbidden cross-tenant one, so short-circuiting the missing
        // case here would make a missing thread cost zero look-ups and a forbidden one cost one - a
        // work-shape existence oracle (#389) even with byte-identical 404 bodies.
        if (Refuse(threadId, await authorizer.AuthorizeAsync(threadId, metadata, AccessAction.Read, ct)) is { } denied)
        {
            return denied;
        }

        // Reachable only with enforcement OFF (an allowed decision over null metadata): still unknown.
        // A deleted original its forks still read is unknown too.
        if (metadata == null || ConversationLineage.IsDeleted(metadata))
        {
            return UnknownThread(threadId);
        }

        var result =
            runId != null
                ? await statusResolver.ResolveByRunIdAsync(threadId, runId, ct)
                : await statusResolver.ResolveByInputIdAsync(threadId, inputId!, ct);

        if (result == null)
        {
            var idKind = runId != null ? "runId" : "inputId";
            var idValue = runId ?? inputId;
            return NotFound(
                new { error = $"Unknown {idKind} '{idValue}' for thread '{threadId}'.", code = $"unknown_{idKind}" }
            );
        }

        return Ok(
            new ConversationStatusResponse
            {
                ThreadId = result.ThreadId,
                RunId = result.RunId,
                Status = ReconcileRunStatusWithLiveState(threadId, result.Status).ToString(),
                Response = result.Response,
            }
        );
    }

    /// <summary>
    /// Reports a run the store still calls in progress as <see cref="ConversationRunStatus.Interrupted"/>
    /// when no live agent holds its conversation. The run died with the process that ran it: a restarted
    /// host never resumes it, and only re-pooling the conversation rewrites the row
    /// (<c>MultiTurnAgentBase.ReconcileRunLedgerAsync</c>). Without this a caller waiting for the run to
    /// finish waited forever (2026-10-23: 22 reviews held their slots for 15 hours after a forced host
    /// restart).
    /// </summary>
    /// <remarks>
    /// Liveness is decided by presence in the pool alone, never by how old the row looks. An agent-owned
    /// thread runs inside its parent's loop rather than the pool, so the pool cannot speak for it and its
    /// persisted status stands.
    /// </remarks>
    private ConversationRunStatus ReconcileRunStatusWithLiveState(string threadId, ConversationRunStatus status) =>
        status == ConversationRunStatus.InProgress
        && !SubAgentSummary.IsAgentOwnedThreadId(threadId)
        && (!agentPool.TryGet(threadId, out var agent) || agent is null)
            ? ConversationRunStatus.Interrupted
            : status;

    /// <summary>
    /// Renames/re-previews a conversation. Closed to machine callers on an agent-owned thread: a
    /// hierarchy row's title is the hierarchy's to state, not another agent's.
    /// </summary>
    [HttpPut("{threadId}/metadata")]
    public async Task<IActionResult> UpdateMetadata(
        string threadId,
        [FromBody] ConversationMetadataUpdate update,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(update);

        if (RefuseMachineCaller(threadId, AgentOwnedThreadWriteCode) is { } refusal)
        {
            return refusal;
        }

        if (await AuthorizeAsync(threadId, AccessAction.Write, ct) is { } denied)
        {
            return denied;
        }

        // Atomic read-modify-write: a title/preview edit races with the pool's binding persistence
        // (provider/workspace/mode written when the agent is created for the first message). Doing a
        // separate LoadMetadata + SaveMetadata here would drop whichever write lost the interleave —
        // exactly the lost-update that stripped the persisted provider. UpdateMetadataAsync serializes
        // the whole cycle so both survive.
        await store.UpdateMetadataAsync(
            threadId,
            existing =>
            {
                var propertiesBuilder =
                    existing?.Properties?.ToBuilder() ?? ImmutableDictionary.CreateBuilder<string, object>();

                if (update.Title != null)
                {
                    propertiesBuilder["title"] = update.Title;
                }

                if (update.Preview != null)
                {
                    propertiesBuilder["preview"] = update.Preview;
                }

                // Ownership is CARRIED, not recomputed. This projection rebuilds the whole row
                // from `existing`, so leaving the four owner columns off would silently unstamp the
                // conversation on every rename - and an unstamped row is one nobody can read.
                return new ThreadMetadata
                {
                    ThreadId = threadId,
                    CurrentRunId = existing?.CurrentRunId,
                    LatestRunId = existing?.LatestRunId,
                    LastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    SessionMappings = existing?.SessionMappings,
                    Properties = propertiesBuilder.ToImmutable(),
                    TenantId = existing?.TenantId,
                    OwnerUserId = existing?.OwnerUserId,
                    OwnerAppId = existing?.OwnerAppId,
                    Visibility = existing?.Visibility,
                };
            },
            ct
        );

        return Ok();
    }

    /// <summary>
    /// Retires the dedicated sandbox of an idle conversation (<see cref="ConversationDedicatedSandbox"/>) and, when
    /// <see cref="ReleaseSandboxRequest.WorkingDirectoryRelPath"/> is given, moves the directory its next sandbox
    /// works in. Retiring sends the gateway nothing: the sandbox stays on it, recorded on the conversation as retired,
    /// until the conversation is deleted, so no DELETE wipes the workspace's command output for the other sandboxes on
    /// it (SBX#372). The workspace files and the conversation, history included, stay, and its next turn gets a fresh
    /// sandbox. A conversation that still runs in the workspace's shared sandbox becomes a dedicated one when a
    /// directory is given, so a conversation from before dedicated sandboxes can be continued jailed; the shared
    /// sandbox itself is never touched.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 400 for a shared-sandbox conversation without a directory, a host without a sandbox registry, or a directory
    /// that is malformed, outside the workspace's own working directory, or unsupported by the conversation's
    /// provider and mode. 409 while it has work in hand, or when a new turn took it during the release. Every refusal
    /// comes before anything changes, except two that come after the sandbox was retired, with nothing stored. The
    /// move's mode is checked again in the same step that stores it, so when a switch into a mode a dedicated sandbox
    /// cannot have (Mini App or browser debugging) was stored during the release, the release answers 400; the switch
    /// itself has already answered 200. A move that could not be stored (the store failed, the thread was deleted, or
    /// its mode kept changing) answers 503; the thread then holds no sandbox, so a retry retires nothing and stores
    /// the move. A failure to record the retirement stores no move either, and fails the request.
    /// </para>
    /// <para>
    /// Not every switch is caught: one whose mode is stored only after the move (it builds its agent first), or one
    /// into a mode without a sandbox, can still leave a dedicated thread in a mode it cannot build in.
    /// </para>
    /// <para>
    /// The release is taken while no agent of the conversation is loaded, under the pool's lock, so it retires only
    /// sandboxes no live agent holds, and the move is stored only after the retirement is recorded; until then the
    /// conversation's next sandbox is held back, so it is always created from the stored directory. This awaits any
    /// release of the conversation already running, so 200 means the retirement is recorded.
    /// </para>
    /// </remarks>
    [HttpPost("{threadId}/sandbox/release")]
    public async Task<IActionResult> ReleaseSandbox(
        string threadId,
        [FromBody] ReleaseSandboxRequest? request,
        CancellationToken ct = default
    )
    {
        if (RefuseMachineCaller(threadId, AgentOwnedThreadWriteCode) is { } refusal)
        {
            return refusal;
        }

        if (await AuthorizeAsync(threadId, AccessAction.Write, ct) is { } denied)
        {
            return denied;
        }

        var metadata = await store.LoadMetadataAsync(threadId, ct);
        if (metadata is null)
        {
            return UnknownThread(threadId);
        }

        if (sandboxSessionRegistry is null)
        {
            return BadRequest(
                new
                {
                    error = "dedicated_sandbox_required",
                    code = "dedicated_sandbox_required",
                    detail = "This host has no sandbox registry, so no conversation on it has a sandbox to release.",
                }
            );
        }

        var dedicated = await ConversationDedicatedSandbox.ReadAsync(store, threadId, ct);
        if (!dedicated && request?.WorkingDirectoryRelPath is null)
        {
            return BadRequest(
                new
                {
                    error = "dedicated_sandbox_required",
                    code = "dedicated_sandbox_required",
                    detail = "Only a conversation with a dedicated sandbox owns one it can release; "
                        + "give WorkingDirectoryRelPath to give an existing conversation one.",
                }
            );
        }

        string? movedTo = null;
        if (request?.WorkingDirectoryRelPath is { } requested)
        {
            try
            {
                movedTo = await ValidateDedicatedWorkingDirectoryAsync(metadata, requested, ct);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(
                    new
                    {
                        error = "working_directory_invalid",
                        code = "working_directory_invalid",
                        detail = ex.Message,
                    }
                );
            }

            // Moving a thread into (or within) a dedicated sandbox keeps its mode, which must be one it may have.
            // The commit checks again, on its own reload, once the sandbox is gone.
            if (await DedicatedModeRefusalAsync(metadata, ct) is { } modeRefusal)
            {
                return DedicatedModeUnsupported(modeRefusal, threadId);
            }
        }

        // The pooled agent holds the sandbox's session id in its tools, so it goes first, and only when the idle
        // sweep would unload it too: a rebuilt agent loses work only this process holds. Busy covers a run in
        // progress as well as accepted input no run has taken yet, decided under the pool's lock.
        if (agentPool.TryGetHandoffState(threadId, out var handoff))
        {
            switch (await agentPool.TryUnloadAgentAsync(threadId, handoff, ct))
            {
                case MultiTurnAgentPool.AgentReleaseOutcome.Busy:
                    return ReleaseWhileRunning(threadId, "the conversation has work in hand");
                case MultiTurnAgentPool.AgentReleaseOutcome.HoldsWork:
                    return ReleaseWhileRunning(threadId, HoldsWorkReason);
                case MultiTurnAgentPool.AgentReleaseOutcome.Released:
                case MultiTurnAgentPool.AgentReleaseOutcome.NotPooled:
                case MultiTurnAgentPool.AgentReleaseOutcome.Replaced:
                default:
                    // Gone, or already replaced: TryRunWhileNotPooled below refuses a replacement.
                    break;
            }
        }

        Func<Task>? commitMove = movedTo is null ? null : () => CommitDedicatedMoveAsync(threadId, movedTo);
        Task? release = null;
        if (
            !agentPool.TryRunWhileNotPooled(
                threadId,
                () =>
                    release = movedTo is null
                        ? sandboxSessionRegistry.RetireOwnedSessionsAsync(threadId, CancellationToken.None)
                        : sandboxSessionRegistry.RetireOwnedSessionsAsync(
                            threadId,
                            movedTo,
                            commitMove!,
                            CancellationToken.None
                        )
            )
        )
        {
            // A turn rebuilt the agent while the old one was disposed. It already holds a sandbox, so neither that
            // sandbox nor the directory it was built for may change under it.
            return ReleaseWhileRunning(threadId, "a new turn took the conversation");
        }

        try
        {
            await release!.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The release goes on without the caller, and nobody else reads how it ends.
            logger.LogInformation(
                "The caller stopped waiting for the sandbox release of thread {ThreadId}; it goes on",
                threadId
            );
            _ = release!.ContinueWith(
                ended => LogAbandonedReleaseFault(ended.Exception!.InnerException!, threadId, movedTo),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            throw;
        }
        catch (DedicatedSandboxModeUnsupportedException ex)
        {
            // A mode switch landed after the check above: the move is not stored, and the thread keeps the mode.
            logger.LogWarning(
                ex,
                "Retired the sandbox of thread {ThreadId}, but its mode changed to one a dedicated sandbox cannot "
                    + "have; directory move {MovedTo} not stored",
                threadId,
                movedTo
            );
            return DedicatedModeUnsupported(ex.Message, threadId);
        }
        catch (MoveNotStoredException ex)
        {
            // The sandbox was retired, then the move was not stored: the store failed, the thread was deleted, or its
            // mode kept changing. The thread keeps its old directory and holds no sandbox, so a retry retires nothing
            // and stores the move again.
            logger.LogError(
                ex.InnerException,
                "Retired the dedicated sandbox of thread {ThreadId}, but storing its move to {MovedTo} failed",
                threadId,
                movedTo
            );
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "sandbox_release_failed",
                    code = "sandbox_release_failed",
                    detail = "The sandbox was retired, but the new working directory was not stored. Retry the release.",
                    threadId,
                }
            );
        }

        var workingDirectory =
            await ConversationWorkingDirectory.ReadAsync(store, threadId)
            ?? throw new InvalidOperationException(
                $"Thread '{threadId}' has a dedicated sandbox but no working directory."
            );
        logger.LogInformation(
            "Released the dedicated sandbox of thread {ThreadId}; its next sandbox works in {WorkingDirectory}",
            threadId,
            workingDirectory
        );
        return Ok(new ReleaseSandboxResponse { WorkingDirectoryRelPath = workingDirectory });
    }

    /// <summary>
    /// Stores a release's move: the new working directory, and the dedicated flag. The stored mode is checked in the
    /// same step, so a mode switch that landed after the route checked it is never committed into a dedicated sandbox
    /// the agent factory would refuse.
    /// </summary>
    /// <remarks>
    /// The mode is resolved outside the store's write lock, then the write goes ahead only if the stored mode id is
    /// still the one that was checked; when it changed, the check runs again, up to <see cref="MoveCommitAttempts"/>
    /// times. The release holds the thread's next sandbox back until this returns, so it never spins for good.
    /// </remarks>
    /// <exception cref="DedicatedSandboxModeUnsupportedException">The stored mode is one a dedicated sandbox cannot
    /// have. Nothing was stored.</exception>
    /// <exception cref="MoveNotStoredException">The conversation or mode store failed, the thread was deleted, or the
    /// mode kept changing. Nothing was stored.</exception>
    private async Task CommitDedicatedMoveAsync(string threadId, string movedTo)
    {
        for (var attempt = 1; ; attempt++)
        {
            bool stored;
            string? checkedModeId;
            try
            {
                (stored, checkedModeId) = await TryStoreMoveAsync(threadId, movedTo);
            }
            catch (Exception ex) when (ex is not DedicatedSandboxModeUnsupportedException)
            {
                // Told apart from a gateway failure: the sandbox is already gone here.
                throw new MoveNotStoredException(ex);
            }

            if (stored)
            {
                return;
            }

            logger.LogInformation(
                "The mode of thread {ThreadId} changed from {CheckedModeId} while its move was stored (attempt "
                    + "{Attempt})",
                threadId,
                checkedModeId,
                attempt
            );
            if (attempt >= MoveCommitAttempts)
            {
                throw new MoveNotStoredException(
                    new InvalidOperationException(
                        $"The mode of thread '{threadId}' kept changing while its move was stored."
                    )
                );
            }
        }
    }

    /// <summary>Logs, once, how a release whose caller stopped waiting failed.</summary>
    private void LogAbandonedReleaseFault(Exception fault, string threadId, string? movedTo) =>
        logger.LogError(
            fault is MoveNotStoredException { InnerException: { } cause } ? cause : fault,
            "The sandbox release of thread {ThreadId}, whose caller stopped waiting, failed; directory move "
                + "{MovedTo} not stored",
            threadId,
            movedTo
        );

    /// <summary>
    /// One try of <see cref="CommitDedicatedMoveAsync"/>: reloads the thread, checks its mode, then stores the move
    /// only if the stored mode id is still the one checked.
    /// </summary>
    /// <returns>Whether the move was stored, and the mode id that was checked.</returns>
    private async Task<(bool Stored, string? CheckedModeId)> TryStoreMoveAsync(string threadId, string movedTo)
    {
        var current =
            await store.LoadMetadataAsync(threadId, CancellationToken.None)
            ?? throw new InvalidOperationException($"Thread '{threadId}' was deleted during the release.");
        var checkedModeId = PropertyString(current, MultiTurnAgentPool.ModePropertyKey);
        if (await DedicatedModeRefusalAsync(current, CancellationToken.None) is { } refusal)
        {
            throw new DedicatedSandboxModeUnsupportedException(refusal);
        }

        var stored = false;
        await store.UpdateMetadataAsync(
            threadId,
            existing =>
            {
                (var next, stored) = WithMoveIfModeUnchanged(existing, threadId, checkedModeId, movedTo);
                return next;
            },
            CancellationToken.None
        );
        return (stored, checkedModeId);
    }

    /// <summary>
    /// The commit's compare-and-set: <paramref name="existing"/> with the move, when its mode id is still
    /// <paramref name="checkedModeId"/>; otherwise <paramref name="existing"/> unchanged.
    /// </summary>
    /// <exception cref="InvalidOperationException">The thread was deleted since it was checked: storing the move
    /// would write it back.</exception>
    private static (ThreadMetadata Metadata, bool Moved) WithMoveIfModeUnchanged(
        ThreadMetadata? existing,
        string threadId,
        string? checkedModeId,
        string movedTo
    )
    {
        if (existing is null)
        {
            throw new InvalidOperationException($"Thread '{threadId}' was deleted during the release.");
        }

        var modeId = PropertyString(existing, MultiTurnAgentPool.ModePropertyKey);
        if (!string.Equals(modeId, checkedModeId, StringComparison.Ordinal))
        {
            return (existing, false);
        }

        var properties = (existing.Properties ?? ImmutableDictionary<string, object>.Empty)
            .SetItem(ConversationWorkingDirectory.PropertyKey, movedTo)
            .SetItem(ConversationDedicatedSandbox.PropertyKey, true);
        return (existing with { Properties = properties }, true);
    }

    /// <summary>How many times <see cref="CommitDedicatedMoveAsync"/> checks a mode that changed under it.</summary>
    private const int MoveCommitAttempts = 3;

    /// <summary>
    /// How long a conversation delete waits to read its sandbox records, which waits for a release of the
    /// conversation already running, and for its sandboxes still being created or adopted. Past it the delete answers
    /// 503 and keeps the conversation.
    /// </summary>
    private static readonly TimeSpan S_ownedSandboxReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The release route's 409 reason when the agent is idle but holds work a rebuild would lose.</summary>
    internal const string HoldsWorkReason =
        "the conversation holds work only this host keeps: a parked or unanswered call, an armed wait, a sub-agent "
        + "or a background task";

    private ConflictObjectResult ReleaseWhileRunning(string threadId, string reason) =>
        WhileRunningConflict(threadId, "release the sandbox", "sandbox_release_while_running", reason);

    /// <summary>409 for a route that refused to <paramref name="action"/> because of work on the conversation.</summary>
    private ConflictObjectResult WhileRunningConflict(string threadId, string action, string code, string reason)
    {
        logger.LogInformation("Request to {Action} for thread {ThreadId} refused: {Reason}", action, threadId, reason);
        return Conflict(
            new
            {
                error = $"Cannot {action}: {reason}.",
                code,
                threadId,
            }
        );
    }

    /// <summary>
    /// Starts deleting the conversation's dedicated sandboxes, the only route that deletes them on a conversation's
    /// behalf: the one this host tracks (an idle unload leaves it, so it may be tracked though no agent is loaded)
    /// and every one the conversation records, retired by a move or left by a restart. The containers only, never the
    /// workspace files. Each is deleted under the credential of the app that created it, the caller's or this
    /// host's; one neither has is logged and left. A failed delete stays tracked, so a workspace release (a backup
    /// restore or a purge) retries it: the deleted conversation's own release route answers unknown thread.
    /// </summary>
    /// <returns>
    /// <c>Kept</c>: the answer, and the conversation must be kept: 409 when an agent of the conversation is pooled again, such as
    /// one a send rebuilt while the old one was disposed (it holds the sandbox); 503 when the conversation's sandbox
    /// records could not be read in time, or one of its sandboxes was still being created or adopted (the records go
    /// with the conversation, so keeping it lets a retry delete every one).
    /// Otherwise <see langword="null"/>: the delete has committed and the conversation may go. <c>Admission</c> then
    /// keeps the conversation closed to new agents, from before its records were read, so no turn starts on it before
    /// it goes; dispose it once the conversation is deleted. Null without a sandbox registry.
    /// </returns>
    /// <remarks>
    /// A delete that times out or whose caller goes away is abandoned before it can delete anything, so the kept
    /// conversation keeps its sandboxes, and the delete releases its own hold at once: the conversation takes turns
    /// again when no other delete still holds it. One that committed first goes on.
    /// </remarks>
    private async Task<(IActionResult? Kept, IDisposable? Admission)> TryStartDeletingOwnedSandboxAsync(
        string threadId,
        CancellationToken ct
    )
    {
        if (sandboxSessionRegistry is not { } registry)
        {
            return (null, null);
        }

        var callerCredential = TryBuildCallerCredential(HttpContext?.Request?.Headers);
        SandboxSessionRegistry.OwnedSessionsDeletion? deletion = null;
        if (
            agentPool.TryHoldAdmissionWhileNotPooled(
                threadId,
                () => deletion = registry.StartDeletingOwnedSessions(threadId, callerCredential)
            )
            is not { } hold
        )
        {
            return (
                WhileRunningConflict(
                    threadId,
                    "delete the conversation",
                    "conversation_delete_while_running",
                    "a new turn took the conversation"
                ),
                null
            );
        }

        // The hold passes to the caller only with a committed delete; every other way out of here releases it, so a
        // throw (a log write, say) cannot leave the conversation closed.
        var transferred = false;
        try
        {
            // Set by the action above, which ran.
            var started = deletion!;
            try
            {
                await started.Read.WaitAsync(S_ownedSandboxReadTimeout, timeProvider, ct);
            }
            catch (Exception ex) when (started.TryAbandon())
            {
                // Kept: this delete's hold ends now, not after the logging below.
                hold.Dispose();
                if (ct.IsCancellationRequested)
                {
                    logger.LogWarning(
                        "The caller stopped waiting for the delete of conversation {ThreadId}; it was abandoned before "
                            + "deleting anything and the conversation is kept",
                        threadId
                    );
                    throw;
                }

                logger.LogError(
                    ex,
                    "Could not read the dedicated sandboxes of conversation {ThreadId}, or one was still being created "
                        + "or adopted when the wait ended; the conversation is kept so a retry deletes them",
                    threadId
                );
                return (
                    StatusCode(
                        StatusCodes.Status503ServiceUnavailable,
                        new
                        {
                            error = "conversation_sandboxes_unreadable",
                            code = "conversation_sandboxes_unreadable",
                            detail = "The conversation's sandboxes could not be read, or one was still being created or "
                                + "adopted, so it was not deleted. Retry the delete.",
                            threadId,
                        }
                    ),
                    null
                );
            }
            catch (Exception ex)
            {
                // Committed just before the wait ended: its sandboxes are going, so the conversation goes too.
                logger.LogWarning(
                    ex,
                    "The delete of conversation {ThreadId} committed as its wait ended; deleting the conversation",
                    threadId
                );
            }

            _ = started.Completion.ContinueWith(
                task =>
                    logger.LogWarning(
                        task.Exception,
                        "Could not delete the dedicated sandbox of deleted conversation {ThreadId}",
                        threadId
                    ),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
            transferred = true;
            return (null, hold);
        }
        finally
        {
            if (!transferred)
            {
                hold.Dispose();
            }
        }
    }

    /// <summary>
    /// Checks a directory a conversation's dedicated sandbox would work in, exactly as building its agent will:
    /// its syntax, the support of the conversation's provider and mode, and containment in its workspace's own
    /// working directory. Returns the normalized directory.
    /// </summary>
    /// <exception cref="ArgumentException">Malformed, or unsupported by the provider or mode.</exception>
    /// <exception cref="InvalidOperationException">Outside the workspace's working directory.</exception>
    private async Task<string> ValidateDedicatedWorkingDirectoryAsync(
        ThreadMetadata metadata,
        string requested,
        CancellationToken ct
    )
    {
        var directory = ConversationWorkingDirectory.Validate(requested);

        // The provider and mode the agent would be built with, resolved as the pool resolves them.
        var providerId = PropertyString(metadata, MultiTurnAgentPool.ProviderPropertyKey);
        if (string.IsNullOrWhiteSpace(providerId))
        {
            providerId = providerRegistry.DefaultProviderId;
        }

        var mode = await ThreadModeAsync(metadata, ct);
        ConversationWorkingDirectory.EnsureSupported(
            providerId,
            mode is not null && ModeCapabilities.Resolve(mode.EnabledCapabilityTools).NeedsSandbox
        );

        var workspaceId = PropertyString(metadata, MultiTurnAgentPool.WorkspacePropertyKey);
        var workspace = await workspaceStore.GetAsync(
            string.IsNullOrWhiteSpace(workspaceId) ? SandboxSessionRegistry.DefaultWorkspaceId : workspaceId,
            ct
        );
        return ConversationDedicatedSandbox.ResolveWorkingDir(directory, workspace?.WorkingDir);
    }

    /// <summary>
    /// Why a dedicated sandbox cannot run in the mode <paramref name="metadata"/> stores, or null when it can. Each
    /// caller passes its own snapshot, so the check reads the mode that snapshot holds.
    /// </summary>
    private async Task<string?> DedicatedModeRefusalAsync(ThreadMetadata metadata, CancellationToken ct) =>
        await ThreadModeAsync(metadata, ct) is { } mode
            ? ConversationDedicatedSandbox.ModeRefusal(ModeCapabilities.Resolve(mode.EnabledCapabilityTools))
            : null;

    /// <summary>The mode the thread's agent would be built with, resolved as the pool resolves it.</summary>
    private async Task<ChatMode?> ThreadModeAsync(ThreadMetadata metadata, CancellationToken ct) =>
        await modeStore.GetModeAsync(
            PropertyString(metadata, MultiTurnAgentPool.ModePropertyKey) ?? SystemChatModes.DefaultModeId,
            ct
        ) ?? await modeStore.GetModeAsync(SystemChatModes.DefaultModeId, ct);

    /// <summary>400 <see cref="ConversationDedicatedSandbox.ModeUnsupportedCode"/>: a dedicated conversation in a
    /// mode it cannot have.</summary>
    private BadRequestObjectResult DedicatedModeUnsupported(string detail, string? threadId) =>
        BadRequest(
            new
            {
                error = ConversationDedicatedSandbox.ModeUnsupportedCode,
                code = ConversationDedicatedSandbox.ModeUnsupportedCode,
                detail,
                threadId,
            }
        );

    /// <summary>
    /// Deletes a conversation and evicts its agent. Closed to machine callers on an agent-owned thread:
    /// destroying a sibling's transcript — and its live agent with it — is the most damaging thing this
    /// controller can be asked to do by id alone. 409 when an agent of the conversation is pooled again, such as one
    /// a send rebuilt while the old one was disposed: nothing else is deleted then. With a sandbox registry, the
    /// conversation is closed to new agents from before its sandboxes are read until it is deleted: a send meanwhile
    /// gets 409 conversation_delete_in_progress rather than a turn the delete would erase.
    /// </summary>
    [HttpDelete("{threadId}")]
    public async Task<IActionResult> Delete(string threadId, CancellationToken ct = default)
    {
        if (RefuseMachineCaller(threadId, AgentOwnedThreadWriteCode) is { } refusal)
        {
            return refusal;
        }

        if (await AuthorizeAsync(threadId, AccessAction.Delete, ct) is { } denied)
        {
            return denied;
        }

        await agentPool.RemoveAgentAsync(threadId);

        var (kept, admission) = await TryStartDeletingOwnedSandboxAsync(threadId, ct);
        if (kept is not null)
        {
            return kept;
        }

        using (admission)
        {
            // Not store.DeleteThreadAsync: a fork reads its original's messages in place, so an original
            // with forks is only marked deleted and kept until its last fork goes.
            // A configured registry has committed the delete at this point, including when it found no sandboxes.
            // Once committed, finish the conversation delete even if the caller leaves.
            var deleteToken = sandboxSessionRegistry is null ? ct : CancellationToken.None;
            _ = await ConversationForks.DeleteAsync(store, threadId, deleteToken);
        }

        // Owner-keyed invalidation (see SubAgentScanCoverageCache's remarks) already covers every
        // mode/provider/restart reset automatically, but a deleted thread id CAN be reused by a caller
        // (ids are not guaranteed server-minted for every path), and a fresh conversation on that id
        // would start "cold" under the same shared NoLiveManager owner the deleted conversation's cold
        // entry was also recorded under — a coincidental owner match that would otherwise resurrect the
        // deleted conversation's stale recovered rows. Forget it explicitly so a reused id always rescans.
        scanCoverageCache.Forget(threadId);

        // Its questions can no longer be answered, and the evicted agent will never settle them.
        pendingQuestions?.ForgetConversation(threadId);

        return NoContent();
    }

    /// <summary>
    /// The settings a fork carries over from its source: what the conversation runs with. Everything
    /// else - usage, context and todo projections, the collaboration identity, provider session ids -
    /// describes the source's own runs and starts empty on the fork. The headless flag
    /// (<see cref="ConversationClientTools.PropertyKey"/>) is deliberately not carried: a fork is a new
    /// conversation someone continues by hand, so it gets the client tools back.
    /// <para>
    /// The sandbox switches are carried too: the working directory, the dedicated flag and read-only egress. A
    /// fork of a dedicated thread is dedicated as well, so it gets a sandbox of its own, jailed to the same
    /// directory, and never shares its source's sandbox (the sandbox key includes the owning thread). Sandboxes are
    /// never shared; the workspace and its files are.
    /// </para>
    /// </summary>
    private static readonly string[] ForkCarriedPropertyKeys =
    [
        MultiTurnAgentPool.ProviderPropertyKey,
        MultiTurnAgentPool.WorkspacePropertyKey,
        MultiTurnAgentPool.ModePropertyKey,
        SystemPromptAugmenter.AppendixPropertyKey,
        ConversationSubAgentModel.PropertyKey,
        ConversationSandboxEnv.PropertyKey,
        ConversationRootReasoningEffort.PropertyKey,
        ConversationWorkingDirectory.PropertyKey,
        ConversationDedicatedSandbox.PropertyKey,
        ConversationReadOnlyEgress.PropertyKey,
    ];

    /// <summary>
    /// Forks a conversation: creates a new, independent conversation whose history is this one's up to
    /// the anchor. Nothing is copied - the fork reads the shared messages in place, under their own ids,
    /// and its own messages continue from the fork point.
    /// </summary>
    /// <remarks>
    /// Needs Write on the source, not just Read: the fork keeps the source's messages alive past its
    /// deletion, so a viewer must not be able to pin a conversation it cannot change. CLI-backed
    /// providers are refused (<c>cli_provider_unsupported</c>): the CLI holds the conversation in its
    /// own session, which a fork of the stored messages would not carry.
    /// </remarks>
    [HttpPost("{threadId}/fork")]
    public async Task<IActionResult> Fork(
        string threadId,
        [FromBody] ForkConversationRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        if (SubAgentSummary.IsAgentOwnedThreadId(threadId))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "forbidden", code = AgentOwnedThreadWriteCode }
            );
        }

        if (await AuthorizeAsync(threadId, AccessAction.Write, ct) is { } denied)
        {
            return denied;
        }

        var source = await store.LoadMetadataAsync(threadId, ct);
        if (source is null || ConversationLineage.IsDeleted(source))
        {
            return UnknownThread(threadId);
        }

        // The provider it would run on, resolved as the agent pool does: a conversation with none
        // stored runs on the default.
        var providerId = PropertyString(source, MultiTurnAgentPool.ProviderPropertyKey);
        if (string.IsNullOrWhiteSpace(providerId))
        {
            providerId = providerRegistry.DefaultProviderId;
        }

        if (ProviderRegistry.IsCliBacked(providerId))
        {
            return Conflict(
                new
                {
                    error = "Conversations on a CLI provider cannot be forked.",
                    code = "cli_provider_unsupported",
                    providerId,
                }
            );
        }

        // A turn running under an id not known yet could own any row of the tail, so it refuses the
        // fork outright; a known one refuses only a fork whose shared history reaches its rows.
        var runState = agentPool.GetRunStateInfo(threadId);
        if (runState.IsInProgress && runState.CurrentRunId is null)
        {
            return Conflict(
                new { error = "The conversation cannot be forked there right now.", code = ForkRefusals.TurnInProgress }
            );
        }

        var resolution = await ConversationForks.ResolveAsync(
            store,
            threadId,
            new ForkAnchor(request.AfterRunId, request.AfterMessageId, request.BeforeMessageId),
            runState.IsInProgress ? runState.CurrentRunId : null,
            ct
        );

        if (resolution.Refusal is { } code)
        {
            logger.LogInformation("Fork of {ThreadId} refused: {Code}", threadId, code);
            return code is ForkRefusals.TurnInProgress or ForkRefusals.PendingDelayedResult
                ? Conflict(new { error = "The conversation cannot be forked there right now.", code })
                : BadRequest(new { error = "The fork anchor is not valid for this conversation.", code });
        }

        var now = timeProvider.GetUtcNow();
        var forkThreadId = $"thread-{now.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";
        var title = string.IsNullOrWhiteSpace(request.Title)
            ? $"{PropertyString(source, "title") ?? "New Conversation"} (fork)"
            : request.Title.Trim();

        var properties = ImmutableDictionary.CreateBuilder<string, object>();
        foreach (var key in ForkCarriedPropertyKeys)
        {
            if (source.Properties?.TryGetValue(key, out var value) == true && value is not null)
            {
                properties[key] = value;
            }
        }

        properties["title"] = title;

        var lineage = await ConversationForks.CreateAsync(
            store,
            forkThreadId,
            resolution,
            authorizer.StampOwnership(
                new ThreadMetadata
                {
                    ThreadId = forkThreadId,
                    LastUpdated = now.ToUnixTimeMilliseconds(),
                    Properties = properties.ToImmutable(),
                }
            ),
            ct
        );
        if (lineage is null)
        {
            // Deleted between the checks above and the write: nothing was created.
            return UnknownThread(threadId);
        }

        logger.LogInformation(
            "Forked {ThreadId} at seq {Seq} into {ForkThreadId}",
            threadId,
            resolution.Point!.Seq,
            forkThreadId
        );

        return StatusCode(
            StatusCodes.Status201Created,
            new ForkConversationResponse
            {
                ThreadId = forkThreadId,
                Title = title,
                ForkedFrom = ToForkOrigin(lineage.ForkedFrom!),
                RootThreadId = lineage.RootThreadId!,
                PrefillText = resolution.EditedMessage is { } edited ? PrefillTextOf(edited) : null,
            }
        );
    }

    /// <summary>
    /// The branch switcher for a conversation: each message on its history after which two or more
    /// conversations of its fork family continue, with the ones this viewer may open.
    /// </summary>
    [HttpGet("{threadId}/branches")]
    public async Task<IActionResult> GetBranches(string threadId, CancellationToken ct = default)
    {
        if (RefuseMachineCaller(threadId, AgentOwnedThreadReadCode) is { } refusal)
        {
            return refusal;
        }

        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        var current = await store.LoadMetadataAsync(threadId, ct);
        if (current is null)
        {
            return UnknownThread(threadId);
        }

        // The family is found by scanning, as the sidebar does: lineage lives on each fork, so the
        // original has no list of its forks to read.
        var root = ConversationLineage.Read(current)?.RootThreadId ?? threadId;
        var family = (await ListAllThreadsAsync(ct))
            .Where(t => t.ThreadId == root || ConversationLineage.Read(t)?.RootThreadId == root)
            .ToDictionary(t => t.ThreadId, StringComparer.Ordinal);
        family[threadId] = current;

        if (family.Count < 2)
        {
            return Ok(new ConversationBranchesResponse { Points = [] });
        }

        // Scope.Admits is the predicate the scoped listing applies, so checking the family already in
        // hand answers "may this viewer see it" without listing the catalog a second time.
        var scope = await authorizer.CreateListScopeAsync(ct);
        var watermark = await store.GetMessageWatermarkAsync(threadId, ct);

        var nodes = new List<BranchNode>(family.Count);
        foreach (var member in family.Values)
        {
            var lineage = ConversationLineage.Read(member);
            nodes.Add(
                new BranchNode(
                    member.ThreadId,
                    lineage?.ForkedFrom,
                    member.ThreadId == threadId ? watermark : 0,
                    lineage?.DeletedAt is null && (scope is null || scope.Admits(member))
                )
            );
        }

        var points = ForkBranches.Compute(
            threadId,
            nodes,
            Comparer<string>.Create(
                (a, b) =>
                    ConversationListOptions
                        .CreationTimestampOf(family[a])
                        .CompareTo(ConversationListOptions.CreationTimestampOf(family[b]))
            )
        );

        return Ok(
            new ConversationBranchesResponse
            {
                Points =
                [
                    .. points.Select(p => new ConversationBranchPoint
                    {
                        AfterMessageId = p.AfterMessageId,
                        AfterSeq = p.AfterSeq,
                        Options =
                        [
                            .. p.Options.Select(o => new ConversationBranchOption
                            {
                                ThreadId = o.ThreadId,
                                Title = PropertyString(family[o.ThreadId], "title") ?? "New Conversation",
                                Current = o.Current,
                            }),
                        ],
                    }),
                ],
            }
        );
    }

    /// <summary>
    /// Every root conversation the store lists, in ONE call: the file store re-reads and sorts its
    /// whole catalog for each call, so paging through it cost one full scan per page.
    /// </summary>
    private async Task<IReadOnlyList<ThreadMetadata>> ListAllThreadsAsync(CancellationToken ct) =>
        await store.ListThreadsAsync(
            int.MaxValue,
            0,
            new ConversationListOptions { ExcludedThreadIdPrefixes = SubAgentSummary.AgentOwnedThreadIdPrefixes },
            ct
        );

    private static ForkOrigin ToForkOrigin(ForkPoint point) =>
        new()
        {
            ThreadId = point.ThreadId,
            MessageId = point.MessageId,
            Seq = point.Seq,
        };

    private static string? PropertyString(ThreadMetadata metadata, string key) =>
        metadata.Properties?.TryGetValue(key, out var value) == true ? value?.ToString() : null;

    /// <summary>The text of the user message an edit-in-fork re-asks, or null when it has none.</summary>
    private static string? PrefillTextOf(PersistedMessage message)
    {
        try
        {
            return MessagePersistenceConverter.FromPersistedMessage(message) is ICanGetText text
                ? text.GetText()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [HttpPost("{threadId}/mode")]
    public async Task<IActionResult> SwitchMode(
        string threadId,
        [FromBody] SwitchModeRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        if (RefuseMachineCaller(threadId, AgentOwnedThreadWriteCode) is { } refusal)
        {
            return refusal;
        }

        if (await AuthorizeAsync(threadId, AccessAction.Write, ct) is { } denied)
        {
            return denied;
        }

        var mode = await modeStore.GetModeAsync(request.ModeId, ct);
        if (mode == null)
        {
            return NotFound(new { error = $"Mode '{request.ModeId}' not found." });
        }
        if (mode.Id == SystemChatModes.MiniWebAppBuilderModeId)
        {
            var metadata = await store.LoadMetadataAsync(threadId, ct);
            var workspaceId =
                metadata?.Properties?.TryGetValue(MultiTurnAgentPool.WorkspacePropertyKey, out var workspaceValue)
                == true
                    ? workspaceValue switch
                    {
                        string id => id,
                        JsonElement { ValueKind: JsonValueKind.String } value => value.GetString(),
                        _ => null,
                    }
                    : null;
            if (workspaceId is null || !await BuilderModeAvailableAsync(workspaceId, ct))
                return NotFound();
        }

        // A dedicated conversation cannot enter a mode its agent factory would refuse. An unreadable flag fails
        // closed, as the factory does.
        if (
            ConversationDedicatedSandbox.ModeRefusal(ModeCapabilities.Resolve(mode.EnabledCapabilityTools)) is
            { } modeRefusal
        )
        {
            bool dedicated;
            try
            {
                dedicated = await ConversationDedicatedSandbox.ReadAsync(store, threadId, ct);
            }
            catch (InvalidOperationException)
            {
                dedicated = true;
            }

            if (dedicated)
            {
                return DedicatedModeUnsupported(modeRefusal, threadId);
            }
        }

        var runState = agentPool.GetRunStateInfo(threadId);
        if (runState.IsInProgress)
        {
            logger.LogWarning(
                "Blocked mode switch for thread {ThreadId} to mode {ModeId} because a run is in progress. CurrentRunId={CurrentRunId}, AgentIsRunning={AgentIsRunning}, RunTaskCompleted={RunTaskCompleted}, IsStale={IsStale}",
                threadId,
                request.ModeId,
                runState.CurrentRunId,
                runState.AgentIsRunning,
                runState.RunTaskCompleted,
                runState.IsStale
            );
            return Conflict(
                new
                {
                    error = "Cannot switch mode while response is streaming.",
                    code = "mode_switch_while_streaming",
                    threadId,
                }
            );
        }

        // HARD block (issue #246): an unanswered AskUserQuestion must not be silently orphaned by a
        // recreate. Checked BEFORE the (warn-only, unchanged) armed-Wait capture below, mirroring how
        // the IsInProgress conflict above is checked first among the hard blocks.
        if (await agentPool.HasPendingAskUserQuestionAsync(threadId, ct))
        {
            logger.LogWarning(
                "Blocked mode switch for thread {ThreadId} to mode {ModeId} because an AskUserQuestion is awaiting an answer.",
                threadId,
                request.ModeId
            );
            return Conflict(
                new
                {
                    error = PendingAskUserQuestionBlockedMessage,
                    code = "mode_switch_blocked_by_pending_ask_user_question",
                    threadId,
                }
            );
        }

        // A mode switch that RECREATES the agent tears down its trigger runtime. If a Wait is armed (the
        // run is parked on a timer, not streaming — so it passed the IsInProgress guard above), the
        // switch is still allowed but the pending wait is discarded; capture that up front so the
        // response can warn the caller. Checked before the switch, since a recreate drops the old agent.
        //
        // Only half of the answer: whether the wait was actually discarded depends on which branch the
        // switch took, which is not known until it has run. See the warning at the bottom.
        var hadArmedWait = await agentPool.HasArmedWaitAsync(threadId, ct);

        // Switching into a sandbox-backed mode (e.g. Workspace Agent) eagerly creates the sandbox
        // session. A gateway rejection or an unreachable gateway must answer a clean 503 — not crash
        // the request with an unhandled 500 (which, in Development, also leaks a stack-trace page).
        var callerCredential = TryBuildCallerCredential(HttpContext?.Request?.Headers);

        MultiTurnAgentPool.AgentSwitchKind switchKind;
        try
        {
            // AFTER the authorization above, never before - see the helper's remarks. Inside the try
            // so its cross-app refusal lands on the same caller_credential_conflict catch below.
            await ReleaseAgentBoundToAnotherUserAsync(threadId, "Mode switch", callerCredential, CallerUserId);

            switchKind = (await agentPool.SwitchModeAsync(threadId, mode, callerCredential, CallerUserId)).Kind;
        }
        catch (AgentBusyException ex)
        {
            // The factory can only serve this switch on the live loop, and a run started between the
            // IsInProgress check above and the swap. Same condition as that check, so the same answer:
            // the thread is untouched and retrying once the run finishes will work.
            logger.LogWarning(
                ex,
                "Blocked mode switch for thread {ThreadId} to mode {ModeId}: the agent factory refused an in-place switch on a running agent.",
                threadId,
                request.ModeId
            );
            return Conflict(
                new
                {
                    error = "Cannot switch mode while response is streaming.",
                    code = "mode_switch_while_streaming",
                    threadId,
                }
            );
        }
        catch (SandboxCredentialConflictException ex)
        {
            return CallerCredentialConflict(threadId, "Mode switch", ex);
        }
        catch (PrincipalConflictException ex)
        {
            return PrincipalConflict(threadId, "Mode switch", ex);
        }
        catch (ConversationAdmissionClosedException)
        {
            return DeleteInProgress(threadId, "Mode switch");
        }
        catch (DedicatedSandboxModeUnsupportedException ex)
        {
            // The thread was shared at the check above, then a sandbox release made it dedicated before the agent
            // was built (the build waits for that move). The factory refused, so nothing was switched or stored.
            logger.LogWarning(
                ex,
                "Mode switch to {ModeId} for thread {ThreadId} refused: the thread became dedicated during the switch",
                request.ModeId,
                threadId
            );
            return DedicatedModeUnsupported(ex.Message, threadId);
        }
        catch (SandboxSessionUnavailableException ex)
        {
            logger.LogWarning(
                ex,
                "Mode switch to {ModeId} for thread {ThreadId} failed: sandbox unavailable (gateway status {StatusCode})",
                request.ModeId,
                threadId,
                ex.StatusCode
            );
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "sandbox_unavailable",
                    code = "sandbox_unavailable",
                    detail = ex.Message,
                    threadId,
                }
            );
        }
        catch (ProviderUnavailableException ex)
        {
            logger.LogWarning(
                ex,
                "Mode switch to {ModeId} for thread {ThreadId} failed: provider {ProviderId} unavailable",
                request.ModeId,
                threadId,
                ex.ProviderId
            );
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "provider_unavailable",
                    code = "provider_unavailable",
                    providerId = ex.ProviderId,
                    detail = ex.Message,
                    threadId,
                }
            );
        }

        // The warning describes a TEARDOWN, so it belongs to the recreate branch alone. An in-place
        // switch keeps the loop and its trigger runtime, so the wait is still armed and telling the
        // caller it was discarded would be plainly false.
        var waitWarning =
            hadArmedWait && switchKind == MultiTurnAgentPool.AgentSwitchKind.Recreated
                ? ArmedWaitDiscardedWarning
                : null;
        // Set by the agent factory while it built this switch: the mode's skill tiers did not fully take.
        var tierWarning = HttpContext?.Items[TierSetupWarningItem] as string;
        return Ok(
            new SwitchModeResponse
            {
                ModeId = mode.Id,
                ModeName = mode.Name,
                Warning =
                    waitWarning is null ? tierWarning
                    : tierWarning is null ? waitWarning
                    : $"{waitWarning} {tierWarning}",
            }
        );
    }

    /// <summary>
    /// Switches a conversation's provider. Mirrors <see cref="SwitchMode"/>: the provider is mutable
    /// while the conversation is idle (its run has completed) and locked only while a run streams.
    /// The thread's current mode and persisted workspace are preserved. An unavailable/unknown target
    /// provider answers a clean 503 rather than evicting the working agent.
    /// </summary>
    [HttpPost("{threadId}/provider")]
    public async Task<IActionResult> SwitchProvider(
        string threadId,
        [FromBody] SwitchProviderRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        if (RefuseMachineCaller(threadId, AgentOwnedThreadWriteCode) is { } refusal)
        {
            return refusal;
        }

        if (await AuthorizeAsync(threadId, AccessAction.Write, ct) is { } denied)
        {
            return denied;
        }

        // A fork's history starts in the conversation it came from, and a CLI provider never replays
        // stored messages - it would run the fork without the history it shows. See Fork.
        if (
            ProviderRegistry.IsCliBacked(request.ProviderId)
            && ConversationLineage.Read(await store.LoadMetadataAsync(threadId, ct))?.ForkedFrom is not null
        )
        {
            return Conflict(
                new
                {
                    error = "A forked conversation cannot move to a CLI provider.",
                    code = "cli_provider_unsupported",
                    providerId = request.ProviderId,
                }
            );
        }

        var runState = agentPool.GetRunStateInfo(threadId);
        if (runState.IsInProgress)
        {
            logger.LogWarning(
                "Blocked provider switch for thread {ThreadId} to provider {ProviderId} because a run is in progress. CurrentRunId={CurrentRunId}, AgentIsRunning={AgentIsRunning}, RunTaskCompleted={RunTaskCompleted}, IsStale={IsStale}",
                threadId,
                request.ProviderId,
                runState.CurrentRunId,
                runState.AgentIsRunning,
                runState.RunTaskCompleted,
                runState.IsStale
            );
            return Conflict(
                new
                {
                    error = "Cannot switch provider while response is streaming.",
                    code = "provider_switch_while_streaming",
                    threadId,
                }
            );
        }

        // Preserve the thread's current mode across the provider swap. Prefer the live agent's mode;
        // fall back to the persisted mode id (then the system default) if the agent was evicted.
        var currentMode = agentPool.GetAgentMode(threadId);
        if (currentMode == null)
        {
            var metadata = await store.LoadMetadataAsync(threadId, ct);
            var persistedModeId =
                metadata?.Properties?.TryGetValue(MultiTurnAgentPool.ModePropertyKey, out var modeObj) == true
                    ? modeObj?.ToString()
                    : null;
            var chatMode =
                await modeStore.GetModeAsync(persistedModeId ?? SystemChatModes.DefaultModeId, ct)
                ?? await modeStore.GetModeAsync(SystemChatModes.DefaultModeId, ct);
            if (chatMode != null)
            {
                currentMode = chatMode; // implicit ChatMode -> AgentProfile (non-null)
            }
        }

        if (currentMode == null)
        {
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new { error = "Could not resolve the conversation's current mode.", threadId }
            );
        }

        // HARD block (issue #246): mirrors SwitchMode — an unanswered AskUserQuestion must not be
        // silently orphaned by a provider recreate. Checked before the warn-only armed-Wait capture.
        if (await agentPool.HasPendingAskUserQuestionAsync(threadId, ct))
        {
            logger.LogWarning(
                "Blocked provider switch for thread {ThreadId} to provider {ProviderId} because an AskUserQuestion is awaiting an answer.",
                threadId,
                request.ProviderId
            );
            return Conflict(
                new
                {
                    error = PendingAskUserQuestionBlockedMessage,
                    code = "provider_switch_blocked_by_pending_ask_user_question",
                    threadId,
                }
            );
        }

        // See SwitchMode: a provider swap that RECREATES the agent discards any armed Wait. Capture it
        // before the switch so the response can warn the caller that a pending park-and-wake was
        // dropped — and see the warning at the bottom for why that is only half the answer.
        var hadArmedWait = await agentPool.HasArmedWaitAsync(threadId, ct);

        // Switching to a sandbox-backed provider eagerly reprovisions; a gateway rejection or an
        // unavailable/unknown provider must answer a clean 503, not crash the request with a 500.
        var callerCredential = TryBuildCallerCredential(HttpContext?.Request?.Headers);

        MultiTurnAgentPool.AgentSwitchKind switchKind;
        try
        {
            // AFTER the authorization above, never before - see the helper's remarks. Inside the try
            // so its cross-app refusal lands on the same caller_credential_conflict catch below.
            await ReleaseAgentBoundToAnotherUserAsync(threadId, "Provider switch", callerCredential, CallerUserId);

            switchKind = (
                await agentPool.SwitchProviderAsync(
                    threadId,
                    request.ProviderId,
                    currentMode,
                    callerCredential,
                    CallerUserId
                )
            ).Kind;
        }
        catch (AgentBusyException ex)
        {
            // See SwitchMode: the factory can only serve this switch on the live loop and a run started
            // after the IsInProgress check above. The thread is untouched; retry once the run finishes.
            logger.LogWarning(
                ex,
                "Blocked provider switch for thread {ThreadId} to provider {ProviderId}: the agent factory refused an in-place switch on a running agent.",
                threadId,
                request.ProviderId
            );
            return Conflict(
                new
                {
                    error = "Cannot switch provider while response is streaming.",
                    code = "provider_switch_while_streaming",
                    threadId,
                }
            );
        }
        catch (SandboxCredentialConflictException ex)
        {
            return CallerCredentialConflict(threadId, "Provider switch", ex);
        }
        catch (PrincipalConflictException ex)
        {
            return PrincipalConflict(threadId, "Provider switch", ex);
        }
        catch (ConversationAdmissionClosedException)
        {
            return DeleteInProgress(threadId, "Provider switch");
        }
        catch (DedicatedSandboxModeUnsupportedException ex)
        {
            return DedicatedModeConflict(threadId, "Provider switch", ex);
        }
        catch (ProviderUnavailableException ex)
        {
            logger.LogWarning(
                ex,
                "Provider switch to {ProviderId} for thread {ThreadId} failed: provider unavailable",
                request.ProviderId,
                threadId
            );
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "provider_unavailable",
                    code = "provider_unavailable",
                    providerId = ex.ProviderId,
                    detail = ex.Message,
                    threadId,
                }
            );
        }
        catch (SandboxSessionUnavailableException ex)
        {
            logger.LogWarning(
                ex,
                "Provider switch to {ProviderId} for thread {ThreadId} failed: sandbox unavailable (gateway status {StatusCode})",
                request.ProviderId,
                threadId,
                ex.StatusCode
            );
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "sandbox_unavailable",
                    code = "sandbox_unavailable",
                    detail = ex.Message,
                    threadId,
                }
            );
        }

        // See SwitchMode: the warning describes a teardown, so it belongs to the recreate branch
        // alone. In place the trigger runtime is kept and the wait is still armed.
        var waitWarning =
            hadArmedWait && switchKind == MultiTurnAgentPool.AgentSwitchKind.Recreated
                ? ArmedWaitDiscardedWarning
                : null;
        // A provider switch rebuilds through the same factory, which stages the mode's skill tiers again.
        var tierWarning = HttpContext?.Items[TierSetupWarningItem] as string;
        return Ok(
            new SwitchProviderResponse
            {
                ProviderId = request.ProviderId,
                Warning =
                    waitWarning is null ? tierWarning
                    : tierWarning is null ? waitWarning
                    : $"{waitWarning} {tierWarning}",
            }
        );
    }

    /// <summary>
    /// The end user this request is attributed to, or null for an app-only or unauthenticated
    /// caller. Handed to <see cref="MultiTurnAgentPool"/> as the principal half of its freeze.
    /// </summary>
    private string? CallerUserId => authorizer.Current?.EffectiveUserId;

    /// <summary>
    /// Loads the conversation's row and decides one action on it, returning the refusal to send or
    /// null when the request may proceed.
    /// </summary>
    /// <remarks>
    /// The row is loaded only while enforcement is on. With it off the decision is
    /// <c>enforcement_disabled</c> for every input, so a read here would be work done purely to be
    /// discarded on the pre-rollout path every existing test runs under.
    /// </remarks>
    /// <param name="threadId">The conversation being addressed.</param>
    /// <param name="action">The action being attempted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// A deleted original that forks still read is refused as unknown whether or not authorization is
    /// enforced: it is kept only for those forks, so to every route it is gone. That check runs after
    /// the authorizer, so an enforced refusal still costs the same work for every id.
    /// </remarks>
    private async Task<IActionResult?> AuthorizeAsync(string threadId, AccessAction action, CancellationToken ct)
    {
        var metadata = await store.LoadMetadataAsync(threadId, ct);
        if (
            authorizer.IsEnforced
            && Refuse(threadId, await authorizer.AuthorizeAsync(threadId, metadata, action, ct)) is { } denied
        )
        {
            return denied;
        }

        return ConversationLineage.IsDeleted(metadata) ? UnknownThread(threadId) : null;
    }

    /// <summary>
    /// The byte-identical 404 every route in this controller returns for a thread id it will not
    /// admit exists - a never-minted id, a refused cross-tenant read, an authorized-but-missing row,
    /// all of it. This is the existence-hiding convention (see <see cref="Refuse"/>'s remarks), not
    /// "row missing": the body, code, and phrasing must stay identical across every call site so none
    /// of them becomes distinguishable from the others and reopens the oracle the 404 exists to close.
    /// Do not vary the body per call site.
    /// </summary>
    /// <param name="threadId">The conversation id to report as not found.</param>
    private ObjectResult UnknownThread(string threadId) => NotFound(UnknownThreadRefusal.Body(threadId));

    /// <summary>
    /// Turns one access decision into the response that carries it, or null when it allowed.
    /// </summary>
    /// <remarks>
    /// The 404 body is BYTE-IDENTICAL to the one a genuinely unknown thread produces, down to the
    /// <c>unknown_thread</c> code and the interpolated id. Any difference - a distinct code, a
    /// different phrasing, even a different field order - would turn the route back into the
    /// existence oracle the 404 is there to close.
    /// </remarks>
    /// <param name="threadId">The conversation being addressed.</param>
    /// <param name="result">The decision.</param>
    private IActionResult? Refuse(string threadId, ConversationAccessResult result)
    {
        if (result.Allowed)
        {
            return null;
        }

        if (result.HidesExistence)
        {
            logger.LogWarning(
                "Conversation {ThreadId} refused as unknown for the current principal: {Reason}",
                threadId,
                result.Reason
            );
            return UnknownThread(threadId);
        }

        if (string.Equals(result.Reason, ConversationAuthorizer.UnauthenticatedReason, StringComparison.Ordinal))
        {
            return StatusCode(StatusCodes.Status401Unauthorized, new { error = "unauthorized", code = result.Reason });
        }

        logger.LogWarning("Conversation {ThreadId} refused: {Reason}", threadId, result.Reason);

        return StatusCode(
            StatusCodes.Status403Forbidden,
            new
            {
                error = "forbidden",
                code = result.Reason,
                threadId,
            }
        );
    }

    /// <summary>
    /// The app-id half of the pool's freeze (Cross-Actor Resume Matrix, #153), answered on every
    /// route that can hit it so the three of them cannot drift apart.
    /// </summary>
    /// <remarks>
    /// The body names no identity at all. <c>ex.Message</c> interpolates the app id the thread is
    /// frozen to, which the refused caller is not entitled to: an editor grantee reaching this
    /// through the UI would learn which service minted the conversation, and that is a fact about
    /// another actor, not about their own request. Both ids stay in the structured log line, and the
    /// WebSocket sibling suppresses the same field. The message itself is unchanged - it still
    /// carries app ids and never an app key - because logs read it and clients no longer do.
    /// </remarks>
    /// <param name="threadId">The conversation being addressed.</param>
    /// <param name="operation">Which route hit the conflict, for the log line.</param>
    /// <param name="ex">The conflict.</param>
    private ConflictObjectResult CallerCredentialConflict(
        string threadId,
        string operation,
        SandboxCredentialConflictException ex
    )
    {
        logger.LogWarning(
            "{Operation} for thread {ThreadId} rejected: caller credential conflict (existing app id {ExistingAppId}, requested app id {RequestedAppId})",
            operation,
            threadId,
            ex.ExistingAppId ?? "(none)",
            ex.RequestedAppId ?? "(none)"
        );

        return Conflict(
            new
            {
                error = "caller_credential_conflict",
                code = "caller_credential_conflict",
                detail = "This conversation belongs to a different caller identity and cannot be continued here.",
                threadId,
            }
        );
    }

    /// <summary>
    /// 409 <c>conversation_delete_in_progress</c>: the conversation is being deleted, so no agent was built for it. A
    /// retry once the delete answers finds the conversation gone, or open again when the delete was abandoned.
    /// </summary>
    private ConflictObjectResult DeleteInProgress(string threadId, string operation)
    {
        logger.LogInformation(
            "{Operation} for thread {ThreadId} refused: the conversation is being deleted",
            operation,
            threadId
        );
        return Conflict(
            new
            {
                error = "conversation_delete_in_progress",
                code = "conversation_delete_in_progress",
                detail = "This conversation is being deleted.",
                threadId,
            }
        );
    }

    /// <summary>
    /// The principal half of the pool's freeze, answered exactly like its app-id sibling: a
    /// <c>409</c> naming what conflicted, never a <c>403</c>. The caller may well be authorized -
    /// what it cannot have is this conversation's LIVE agent, which is bound to another person.
    /// </summary>
    /// <param name="threadId">The conversation being addressed.</param>
    /// <param name="operation">Which route hit the conflict, for the log line.</param>
    /// <param name="ex">The conflict.</param>
    private ConflictObjectResult PrincipalConflict(string threadId, string operation, PrincipalConflictException ex)
    {
        logger.LogWarning(
            "{Operation} for thread {ThreadId} rejected: principal conflict (existing user {ExistingUserId}, requested user {RequestedUserId})",
            operation,
            threadId,
            ex.ExistingUserId ?? "(none)",
            ex.RequestedUserId ?? "(none)"
        );

        return Conflict(
            new
            {
                error = "principal_conflict",
                code = "principal_conflict",

                // Word for word what the WebSocket sibling sends, and for the same reason: ex.Message
                // interpolates BOTH stable user ids, and this caller has not been authorized to learn who
                // else uses the conversation. The ids stay in the structured log line above, where the
                // operator reading them already has the tenant. Two transports answering one condition
                // must not disagree about that - suppressing on one and disclosing on the other only
                // tells an attacker which door to use.
                detail = "This conversation's agent is in use by a different user and cannot be continued here.",
                threadId,
            }
        );
    }

    /// <summary>
    /// Releases a pooled agent frozen to a DIFFERENT user than this request's caller, so a caller the
    /// policy has already allowed gets an agent of their own instead of colliding with the owner's
    /// (#376).
    /// </summary>
    /// <remarks>
    /// <para>
    /// MUST be called only AFTER <see cref="AuthorizeAsync"/> has allowed the action. It is not a
    /// guard and decides nothing about access; it acts on the pool for a caller who is already
    /// entitled to write. Called before the decision it would be worse than the bug it fixes: any
    /// tenant member could evict a stranger's live agent by id alone, learning
    /// nothing from their own 404 while the owner pays for it.
    /// </para>
    /// <para>
    /// The sandbox answer, recorded in <c>docs/deployment/AUTH_ENFORCE.md</c>: a grantee DOES inherit
    /// the owner's sandbox, and this remark previously claimed the opposite. For a thread on the
    /// workspace's SHARED sandbox, releasing clears the pool entry only, which never destroys the
    /// gateway session behind it; the recreate resolves the same
    /// workspace id back out of persisted metadata, and the session cache is keyed
    /// <c>(workspaceId, appId)</c>, and an interactive UI caller presents no credential of their own,
    /// so the registry resolves <c>credential ?? _defaultCredential</c> and keys on the CONFIGURED
    /// DEFAULT app id - the same one for everyone signed in, and never null. Both users therefore key
    /// the same entry and get the same live session - same id, same host path. So this
    /// costs ZERO sandbox provisions (it is a cache hit) plus the pooled agent's in-memory-only state,
    /// and sharing a conversation today shares its filesystem. Whether that should be so is an open
    /// product decision tracked in #417; for a shared-sandbox thread this releases the agent, never the
    /// sandbox. A thread with a DEDICATED sandbox differs only in that the sandbox is the conversation's
    /// alone: it too stays when the agent goes, and the grantee's next turn reuses it, jailed to the same
    /// working directory.
    /// </para>
    /// <para>
    /// The reads below are ONE look at one entry, and the release re-validates that same entry under
    /// the pool's per-thread lock before it removes anything (#418). Three things follow, and none of
    /// them is best-effort any more. A run in progress is left in place, and so is an input that has
    /// been accepted and not yet started - both count as work in hand, so a turn a sender already holds
    /// a receipt for is not discarded by a handoff. An entry that was REPLACED between the look and the
    /// release is left alone rather than disposed, because the decision made here no longer describes
    /// it. And the owner and the app id come from one entry, so the cross-app compare can no longer be
    /// decided against a thread state that never existed - a vanished entry now reports absence rather
    /// than a null app id indistinguishable from "never frozen".
    /// </para>
    /// <para>
    /// What is still not guaranteed, stated so the paragraph above is not read as more: the pool
    /// answers what it DID, and this method acts on that answer, but a handoff refused as busy is
    /// refused for as long as work keeps arriving on that thread. The accepted-input marker is also
    /// bounded (<c>MultiTurnAgentPool.AcceptedInputGrace</c>): an agent that accepts an input and then
    /// wedges stops pinning the entry once the grace elapses, because refusing every future handoff for
    /// that conversation forever is a worse failure than the one being prevented.
    /// </para>
    /// <para>
    /// The app-id freeze (<see cref="SandboxCredentialConflictException"/>) is NOT released alongside
    /// this, and enforcing that is this method's job rather than the pool's. It is the boundary between
    /// SERVICES, not between people: an app-only S2S caller has no <c>EffectiveUserId</c> to hold a
    /// grant with, so there is no authorization verdict here that could stand in for one, and the
    /// cross-actor resume matrix (#153) pins that refusal on purpose.
    /// </para>
    /// <para>
    /// Saying so is not enough, because the release itself is what drops it: <c>RemoveAgentAsync</c>
    /// takes the whole entry, including the <c>CallerCredential</c> the app-id compare reads, so the
    /// recreate that follows finds nothing to compare against and re-freezes the conversation to
    /// whatever app the NEW caller presents. So the freeze is read HERE, before the removal makes it
    /// unreadable, and a mismatch raises the same exception the pool would have raised - the routes map
    /// it to the same <c>409 caller_credential_conflict</c> either way. The gap was invisible to the
    /// #153 matrix because an app-only caller returns above without ever reaching the removal; it takes
    /// a caller with BOTH a user id and a different app id - a grantee signing in through the UI to a
    /// conversation an S2S app minted - to reach it.
    /// </para>
    /// </remarks>
    /// <param name="threadId">The conversation whose pooled agent may need releasing.</param>
    /// <param name="operation">Which route is releasing, for the log line.</param>
    /// <param name="callerCredential">
    /// This request's sandbox credential, or <c>null</c> for an interactive UI caller. Compared against
    /// the app id the thread is frozen to so the release cannot launder a cross-actor takeover.
    /// </param>
    /// <param name="callerUserId">
    /// This request's <c>EffectiveUserId</c>, read by the caller before any work moved off the request, or
    /// <c>null</c> for an app-only caller.
    /// </param>
    /// <param name="abandoned">
    /// Cancelled once the caller has stopped waiting (a REST turn past its deadline). The pool checks it under
    /// its lock just before it removes the entry, so a caller that gave up leaves the owner's agent pooled.
    /// </param>
    /// <exception cref="SandboxCredentialConflictException">
    /// Thrown when this caller's app id differs from the one the thread's agent was created under.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown, with the entry left pooled, when the release would remove it and <paramref name="abandoned"/> is
    /// cancelled.
    /// </exception>
    private async Task ReleaseAgentBoundToAnotherUserAsync(
        string threadId,
        string operation,
        SandboxCredential? callerCredential,
        string? callerUserId,
        CancellationToken abandoned = default
    )
    {
        if (callerUserId is null)
        {
            // An app-only caller (or enforcement off) carries no user to compare, and the pool's
            // principal guard short-circuits on a null on either side. Nothing to release.
            return;
        }

        // ONE look, and every fact this method decides on comes out of it (#418). Absence is its own
        // answer here: previously the owner and the app id were two unlocked lookups that both
        // answered null for a thread with no entry, so a vanished entry read as "frozen to no app".
        if (!agentPool.TryGetHandoffState(threadId, out var handoff))
        {
            return;
        }

        var boundTo = handoff.OwnerUserId;
        if (boundTo is null || string.Equals(boundTo, callerUserId, StringComparison.Ordinal))
        {
            return;
        }

        // Before anything is torn down, and before the busy exit below: the app-id refusal is
        // unconditional, so it must not depend on whether someone happens to be streaming.
        var frozenAppId = handoff.CallerAppId;
        var requestedAppId = callerCredential?.AppId;
        if (!string.Equals(frozenAppId, requestedAppId, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "{Operation} for thread {ThreadId} refused a handoff across app identities: frozen to {ExistingAppId}, requested {RequestedAppId}",
                operation,
                threadId,
                frozenAppId ?? "(none)",
                requestedAppId ?? "(none)"
            );
            throw new SandboxCredentialConflictException(threadId, frozenAppId, requestedAppId);
        }

        // The pool decides and acts in one step. Answering on this outcome rather than on the read
        // above is the point: a run that started in between, or an entry that was replaced in
        // between, is reported as such instead of being torn down anyway.
        var outcome = await agentPool.TryReleaseIdleAgentAsync(threadId, handoff, abandoned);
        switch (outcome)
        {
            case MultiTurnAgentPool.AgentReleaseOutcome.Released:
                logger.LogInformation(
                    "{Operation} for thread {ThreadId} released the agent bound to another user so an authorized caller gets their own",
                    operation,
                    threadId
                );
                break;

            case MultiTurnAgentPool.AgentReleaseOutcome.Busy:
                logger.LogInformation(
                    "{Operation} for thread {ThreadId} left the agent bound to another user in place: it has work in hand",
                    operation,
                    threadId
                );
                break;

            case MultiTurnAgentPool.AgentReleaseOutcome.NotPooled:
            case MultiTurnAgentPool.AgentReleaseOutcome.Replaced:
            case MultiTurnAgentPool.AgentReleaseOutcome.HoldsWork: // only TryUnloadAgentAsync answers it
            default:
                // Either way the entry this method reasoned about is gone, and the next caller through
                // gets its own look at whatever is there now.
                logger.LogInformation(
                    "{Operation} for thread {ThreadId} released nothing: the entry it read was {Outcome}",
                    operation,
                    threadId,
                    outcome
                );
                break;
        }
    }

    /// <summary>Lists the grants on a conversation. Reading the roster is a read of the resource.</summary>
    /// <param name="threadId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{threadId}/shares")]
    public async Task<IActionResult> ListShares(string threadId, CancellationToken ct = default)
    {
        if (await AuthorizeAsync(threadId, AccessAction.Read, ct) is { } denied)
        {
            return denied;
        }

        var tenantId = authorizer.Current?.TenantId;
        if (tenantId is null)
        {
            return Ok(Array.Empty<ConversationShareResponse>());
        }

        var grants = await authorizer.Grants.ListGrantsForResourceAsync(
            tenantId,
            ConversationAuthorizer.ConversationRef(threadId),
            ct
        );

        return Ok(
            grants
                .Select(g => new ConversationShareResponse
                {
                    ThreadId = threadId,
                    SubjectId = g.SubjectId,
                    Role = g.Role == GrantRole.Editor ? "editor" : "viewer",
                    GrantedBy = g.GrantedBy,
                    GrantedAtUnixMs = g.GrantedAt.ToUnixTimeMilliseconds(),
                    ExpiresAtUnixMs = g.ExpiresAt?.ToUnixTimeMilliseconds(),
                })
                .ToArray()
        );
    }

    /// <summary>
    /// Shares a conversation with one named person (spec 8.4). Idempotent: re-sharing with a
    /// different role replaces the grant rather than adding a second one.
    /// </summary>
    /// <remarks>
    /// <c>Share</c> is its own action, not a flavour of <c>Write</c>: by the rights table of 7.4.1
    /// a grantee - including an <c>editor</c> - may not re-share, and a tenant admin may not share
    /// on the owner's behalf. Routing this through <c>Write</c> would hand both of them the right.
    /// </remarks>
    /// <param name="threadId">The conversation.</param>
    /// <param name="request">Who to share with, and as what.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{threadId}/shares")]
    public async Task<IActionResult> AddShare(
        string threadId,
        [FromBody] ConversationShareRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        if (ParseGrantRole(request.Role) is not { } role)
        {
            return BadRequest(
                new
                {
                    error = "invalid_role",
                    code = "invalid_role",
                    detail = "Role must be 'viewer' or 'editor'.",
                    threadId,
                }
            );
        }

        if (string.IsNullOrWhiteSpace(request.SubjectId))
        {
            return BadRequest(
                new
                {
                    error = "invalid_subject",
                    code = "invalid_subject",
                    detail = "SubjectId must be the '{tid}:{oid}' pair of the person to share with.",
                    threadId,
                }
            );
        }

        var metadata = await store.LoadMetadataAsync(threadId, ct);
        if (Refuse(threadId, await authorizer.AuthorizeAsync(threadId, metadata, AccessAction.Share, ct)) is { } denied)
        {
            return denied;
        }

        // Reachable only while enforcement is off, where the whole model is inert; a grant written
        // with no principal would name nobody as its grantor.
        if (authorizer.Current is not { } principal || metadata is null)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "sharing_unavailable",
                    code = "sharing_unavailable",
                    detail = "Sharing requires Identity:Enforce and an authenticated principal.",
                    threadId,
                }
            );
        }

        var now = authorizer.Clock.GetUtcNow();

        await authorizer.Grants.GrantAsync(
            new ResourceGrant
            {
                TenantId = principal.TenantId,
                Resource = ConversationAuthorizer.ConversationRef(threadId),
                SubjectId = request.SubjectId,
                Role = role,
                GrantedBy = principal.EffectiveUserId ?? principal.Actor.Id,
                GrantedAt = now,
                ExpiresAt = request.ExpiresAtUnixMs is { } expires
                    ? DateTimeOffset.FromUnixTimeMilliseconds(expires)
                    : null,
            },
            ct
        );

        await SetVisibilityAsync(threadId, Visibility.Shared, ct);

        logger.LogInformation(
            "Conversation {ThreadId} shared with {SubjectId} as {Role}.",
            threadId,
            request.SubjectId,
            role
        );

        return Ok(
            new ConversationShareResponse
            {
                ThreadId = threadId,
                SubjectId = request.SubjectId,
                Role = role == GrantRole.Editor ? "editor" : "viewer",
                GrantedBy = principal.EffectiveUserId ?? principal.Actor.Id,
                GrantedAtUnixMs = now.ToUnixTimeMilliseconds(),
                ExpiresAtUnixMs = request.ExpiresAtUnixMs,
            }
        );
    }

    /// <summary>Revokes one person's grant on a conversation.</summary>
    /// <remarks>
    /// Answers <c>204</c> whether or not a row was removed. A revoke is a statement about the end
    /// state, and a <c>404</c> for "there was no grant" would let anyone entitled to revoke
    /// enumerate who a conversation is shared with without reading the roster.
    /// </remarks>
    /// <param name="threadId">The conversation.</param>
    /// <param name="subjectId">The person whose grant is removed.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{threadId}/shares/{subjectId}")]
    public async Task<IActionResult> RemoveShare(string threadId, string subjectId, CancellationToken ct = default)
    {
        if (await AuthorizeAsync(threadId, AccessAction.Share, ct) is { } denied)
        {
            return denied;
        }

        if (authorizer.Current is not { } principal)
        {
            return NoContent();
        }

        var resource = ConversationAuthorizer.ConversationRef(threadId);
        _ = await authorizer.Grants.RevokeAsync(principal.TenantId, resource, subjectId, ct);

        // Visibility is STORED, not derived (spec 8.3), so the transition back to Private has to be
        // made by whoever removed the last grant - otherwise `Shared` outlives the sharing, and a
        // conversation reads as shared with nobody forever.
        if (!await authorizer.Grants.HasAnyGrantAsync(principal.TenantId, resource, authorizer.Clock.GetUtcNow(), ct))
        {
            await SetVisibilityAsync(threadId, Visibility.Private, ct);
        }

        return NoContent();
    }

    /// <summary>Parses the wire role. An unrecognised value is refused, never defaulted.</summary>
    private static GrantRole? ParseGrantRole(string? role) =>
        role switch
        {
            "viewer" => GrantRole.Viewer,
            "editor" => GrantRole.Editor,
            _ => null,
        };

    /// <summary>
    /// Moves a conversation between <see cref="Visibility.Private"/> and
    /// <see cref="Visibility.Shared"/> through the store's atomic read-modify-write, so the change
    /// cannot clobber a concurrent title edit or binding write.
    /// </summary>
    private Task SetVisibilityAsync(string threadId, Visibility visibility, CancellationToken ct) =>
        store.UpdateMetadataAsync(
            threadId,
            existing => new ThreadMetadata
            {
                ThreadId = threadId,
                CurrentRunId = existing?.CurrentRunId,
                LatestRunId = existing?.LatestRunId,
                LastUpdated = existing?.LastUpdated ?? timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                SessionMappings = existing?.SessionMappings,
                Properties = existing?.Properties,
                TenantId = existing?.TenantId,
                OwnerUserId = existing?.OwnerUserId,
                OwnerAppId = existing?.OwnerAppId,
                Visibility = visibility,
            },
            ct
        );

    /// <summary>
    /// Reads the caller-forwarded <c>X-Sbx-App-Id</c> / <c>X-Sbx-App-Key</c> headers (the same names
    /// <c>Program.cs</c>'s <c>AddSandboxAuthHeaders</c> writes for the sample's own outbound gateway
    /// calls) and, when an app id is present, builds a <see cref="SandboxCredential"/> to pass through
    /// as the pool's <c>callerCredential</c>. This is a per-request VALUE only — it is never persisted
    /// to <see cref="ThreadMetadata.Properties"/> or logged; the pool freezes it against the thread's
    /// first-writer app id and re-validates it on every subsequent call (issue #153 M2).
    /// <para>
    /// Deliberately does not call <see cref="SandboxCredential.ValidateKeyOrThrow"/>: a malformed
    /// caller-forwarded key isn't this controller's concern to reject — the gateway itself validates
    /// the key on the actual sandbox call, so a bad key surfaces there instead of as an unrelated 500
    /// here.
    /// </para>
    /// <para>
    /// Absent app id means "no caller credential" (the plain interactive-UI default), matching
    /// <see cref="SandboxCredentialConflictException"/>'s null-app-id convention. An app id with no
    /// key is still forwarded — key presence/shape is the gateway's concern, not this guard's.
    /// <paramref name="headers"/> itself may be <c>null</c> (e.g. an action invoked directly without
    /// an <c>HttpContext</c>), which is likewise treated as "no caller credential".
    /// </para>
    /// </summary>
    private static SandboxCredential? TryBuildCallerCredential(IHeaderDictionary? headers)
    {
        if (headers == null)
        {
            return null;
        }

        var appId = headers[SandboxCredential.AppIdHeader].ToString();
        if (string.IsNullOrEmpty(appId))
        {
            return null;
        }

        var appKey = headers[SandboxCredential.AppKeyHeader].ToString();
        return new SandboxCredential(appId, appKey);
    }

    /// <summary>
    /// Fixes legacy persisted messages where content_block_start leaked "{}" into FunctionArgs,
    /// producing invalid JSON like {}{"query":"..."}.
    /// </summary>
    private static IMessage FixLegacyDoubledArgs(IMessage msg)
    {
        return msg switch
        {
            ToolCallMessage tc when NeedsArgsFix(tc.FunctionArgs) => tc with
            {
                FunctionArgs = StripLeadingEmptyObject(tc.FunctionArgs!),
            },
            _ => msg,
        };
    }

    private static bool NeedsArgsFix(string? args)
    {
        return args is not null && args.StartsWith("{}{", StringComparison.Ordinal);
    }

    private static string StripLeadingEmptyObject(string args)
    {
        return args[2..]; // Remove leading "{}"
    }
}
