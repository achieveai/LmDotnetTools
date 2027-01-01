using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using AchieveAi.LmDotnetTools.AnthropicProvider.Agents;
using AchieveAi.LmDotnetTools.AnthropicProvider.Models;
using AchieveAi.LmDotnetTools.ClaudeAgentSdkProvider.Configuration;
using AchieveAi.LmDotnetTools.CodexSdkProvider.Configuration;
using AchieveAi.LmDotnetTools.CodexSdkProvider.Models;
using AchieveAi.LmDotnetTools.CopilotSdkProvider.Configuration;
using AchieveAi.LmDotnetTools.GithubCopilotProvider.Agents;
using AchieveAi.LmDotnetTools.GithubCopilotProvider.Auth;
using AchieveAi.LmDotnetTools.GithubCopilotProvider.Models;
using AchieveAi.LmDotnetTools.GithubCopilotProvider.Reasoning;
using AchieveAi.LmDotnetTools.LmAgentInfra;
using AchieveAi.LmDotnetTools.LmAgentInfra.Agents;
using AchieveAi.LmDotnetTools.LmAgentInfra.Auth;
using AchieveAi.LmDotnetTools.LmAgentInfra.Capabilities;
using AchieveAi.LmDotnetTools.LmAgentInfra.Context;
using AchieveAi.LmDotnetTools.LmAgentInfra.Lifecycle;
using AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;
using AchieveAi.LmDotnetTools.LmCore.AgentRuntime;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmCore.Utils;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.Collaboration;
using AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence.Sqlite;
using AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;
using AchieveAi.LmDotnetTools.LmMultiTurn.TodoBoard;
using AchieveAi.LmDotnetTools.LmStreaming.AspNetCore.Extensions;
using AchieveAi.LmDotnetTools.LmStreaming.Sample.Triggers;
using AchieveAi.LmDotnetTools.LmTestUtils;
using AchieveAi.LmDotnetTools.LmWorkflow;
using AchieveAi.LmDotnetTools.LmWorkflow.Runtime;
using AchieveAi.LmDotnetTools.LmWorkflow.Tools;
using AchieveAi.LmDotnetTools.McpMiddleware.Extensions;
using AchieveAi.LmDotnetTools.McpServer.AspNetCore.Extensions;
using AchieveAi.LmDotnetTools.Misc.Configuration;
using AchieveAi.LmDotnetTools.Misc.Utils;
using AchieveAi.LmDotnetTools.Misc.Web.Jina;
using AchieveAi.LmDotnetTools.OpenAIProvider.Agents;
using AchieveAi.LmDotnetTools.OpenAiResponsesProvider.Agents;
using AchieveAi.LmDotnetTools.OpenAiResponsesProvider.Models;
using AchieveAi.LmDotnetTools.Sandbox;
using LmStreaming.Sample.Auth;
using LmStreaming.Sample.Configuration;
using LmStreaming.Sample.Controllers;
using LmStreaming.Sample.Identity;
using LmStreaming.Sample.Models;
using LmStreaming.Sample.Persistence;
using LmStreaming.Sample.SandboxApps;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.Services.Discovery;
using LmStreaming.Sample.Services.RemoteMcp;
using LmStreaming.Sample.Tools;
using LmStreaming.Sample.WebSocket;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using Serilog;
using Serilog.Enrichers.CallerInfo;
using Serilog.Events;
using Serilog.Exceptions;
using Serilog.Formatting.Compact;
using Vite.AspNetCore;

// Load .env file from workspace root (if it exists)
EnvironmentHelper.LoadEnvIfNeeded(FindEnvFile());

// Bootstrap Serilog for early logging (before host is built)
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateBootstrapLogger();

// The static logger this run installed: the bootstrap, then the host's own once the host is built.
var ownLogger = Log.Logger;
try
{
    Log.Information("Starting LmStreaming.Sample application");

    // Eagerly load + validate the system chat modes so a broken Prompts.yaml (or one missing a
    // required mode — e.g. an operator edit, or a partial deploy pairing new binaries with a stale
    // yaml) kills the boot HERE with the clear validation message, instead of booting a host that
    // looks healthy and 500s every mode-touching request (#628 / PR #630 F-001).
    SystemChatModes.EnsureLoadedAtStartup();

    var builder = WebApplication.CreateBuilder(args);

    // Bridge the operator-facing flat env var LMSTREAMING_S2S_INBOUND_SECRET into the section key the
    // InboundS2SAuth filter actually reads (Auth:S2SInboundSecret). The standard env-var provider only
    // maps the double-underscore form (Auth__S2SInboundSecret) into that section, so the documented
    // flat name would otherwise land in an unrelated key and silently leave the inbound guard DISABLED
    // (issue #153). Anything already bound to the section key (appsettings.json or Auth__S2SInboundSecret)
    // wins — this only fills the gap for the documented flat name.
    var s2sInboundSecretEnv = Environment.GetEnvironmentVariable("LMSTREAMING_S2S_INBOUND_SECRET");
    if (
        !string.IsNullOrWhiteSpace(s2sInboundSecretEnv)
        && string.IsNullOrWhiteSpace(builder.Configuration[InboundS2SAuthAttribute.SecretConfigKey])
    )
    {
        builder.Configuration[InboundS2SAuthAttribute.SecretConfigKey] = s2sInboundSecretEnv;
    }

    // Configure Serilog from appsettings.json with all enrichers
    _ = builder.Host.UseSerilog(
        (context, services, configuration) =>
        {
            var logPath = Path.Combine(AppContext.BaseDirectory, "logs", "lmstreaming-.jsonl");

            _ = configuration
                .ReadFrom.Configuration(context.Configuration)
                .ReadFrom.Services(services)
                .Enrich.FromLogContext()
                .Enrich.WithMachineName()
                .Enrich.WithThreadId()
                .Enrich.WithExceptionDetails()
                .Enrich.WithProperty("Application", "LmStreaming.Sample")
                // Add caller info (file path, line number, method name, namespace) to Warning and above
                // only. The enricher captures and demystifies a full stack trace per event; on the
                // per-chunk Debug/Information stream that was ~69% of the host's busy thread time.
                // Request completion lines are left out too: see HostLogging.
                .Enrich.OnWarningsExceptRequestLines(enrich =>
                    enrich.WithCallerInfo(
                        includeFileInfo: true,
                        assemblyPrefix: "AchieveAi.", // Match our assemblies
                        filePathDepth: 3
                    ) // Include last 3 path segments
                )
                // File sink with structured JSON (includes all enriched properties)
                .WriteTo.File(
                    new CompactJsonFormatter(),
                    logPath,
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: context.Configuration.GetValue<long?>("LmStreaming:LogFileSizeLimitBytes")
                        ?? 1_073_741_824,
                    rollOnFileSizeLimit: true,
                    retainedFileCountLimit: 7,
                    shared: true
                )
                // Console sink with readable format
                .WriteTo.Console(
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}{NewLine}    {Message:lj}{NewLine}{Exception}"
                );

            Log.Information("Serilog configured. Log file location: {LogPath}", logPath);
        }
    );

    // Add LmStreaming services
    _ = builder.Services.AddLmStreaming(options =>
    {
        options.WebSocketPath = "/ws";
        options.WriteIndentedJson = builder.Environment.IsDevelopment();

        // Bound from configuration, not left at the default (#346). The default is empty, which
        // admits no cross-origin caller - correct, and the right default - but until this line
        // existed an operator had no way to change it, so `LmStreaming:AllowedOrigins` was a
        // setting the deployment documentation named and the host ignored.
        options.AllowedOrigins =
            builder.Configuration.GetSection("LmStreaming:AllowedOrigins").Get<List<string>>() ?? [];
    });
    _ = builder
        .Services.AddOptions<AgentOutputTokenOptions>()
        .Bind(builder.Configuration.GetSection(AgentOutputTokenOptions.SectionName))
        .Validate(options => options.Validate().Succeeded, "Invalid AgentOutputTokens configuration.")
        .ValidateOnStart();
    _ = builder.Services.AddSingleton(sp => new AgentOutputTokenPolicy(
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentOutputTokenOptions>>().Value
    ));

    // Service-to-service lifecycle observation and remote tool approval (ADR 0003 + ADR 0005). Both
    // are off unless the matching `Lifecycle:*:Enabled` flag is set, and this file carries no default
    // for either — an absent section reads as disabled.
    _ = builder.Services.AddLifecycleDelivery(builder.Configuration);
    _ = builder.Services.AddRemoteToolApproval(builder.Configuration);

    // AddLifecycleControlPlane is called unconditionally, and the disabled case is the one that needs
    // it. The SDK emits an ApplicationPartAttribute for every referenced assembly that references MVC,
    // so LmAgentInfra's controllers — the lifecycle ones included — are discovered here whether or not
    // this sample asked for them. With the flags off those two would be published and unconstructible,
    // because their dependencies are registered only when the flags are on. This removes them. The
    // sample's existing surface, api/auth/webhook and api/auth/egress-keys among it, is untouched:
    // this host supplied the application part, so the method leaves the rest of that assembly alone.
    _ = builder.Services.AddControllers().AddLifecycleControlPlane(builder.Configuration);
    _ = builder.Services.AddEndpointsApiExplorer();

    // P1 slice 1 (#301): the tenant registry, the principal pipeline and — only when an Entra app
    // registration is configured — the JWT bearer handler. Inert by default: with Identity:Enforce
    // false every request resolves to the development principal, which is what keeps the existing
    // surface working unchanged.
    _ = builder.Services.AddSampleIdentity(builder.Configuration);

    _ = builder.Services.AddSingleton(sp =>
    {
        var catalog = SandboxAppCatalog.Load(
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IHostEnvironment>().IsDevelopment()
                || sp.GetRequiredService<IHostEnvironment>().IsEnvironment("MiniAppLocalTest")
        );
        if (catalog.ProductionActivationBlocked)
            sp.GetRequiredService<ILogger<SandboxAppCatalog>>()
                .LogError("Mini Web App activation is disabled outside Development pending front-door trust review");
        return catalog;
    });
    _ = builder.Services.AddSingleton<SandboxAppInstanceStore>();
    _ = builder.Services.AddSingleton<SandboxAppAccess>();
    _ = builder.Services.AddSingleton<SandboxAppDiscovery>();
    _ = builder.Services.AddSingleton(sp =>
    {
        var configuration = sp.GetRequiredService<IConfiguration>();
        var options = configuration.GetSection("BrowserDebug").Get<BrowserDebugOptions>() ?? new BrowserDebugOptions();
        options.GatewayAppId =
            configuration["BrowserDebug:GatewayAppId"] ?? configuration["SandboxGateway:AppId"] ?? "lmstreaming-sample";
        return options;
    });
    _ = builder.Services.AddSingleton<BrowserDebugBindingStore>();
    _ = builder.Services.AddSingleton<BrowserDebugAccess>();
    _ = builder.Services.AddSingleton<SandboxAppCapability>();
    _ = builder.Services.AddSingleton<ISandboxAppModeReadiness, SandboxAppModeReadiness>();

    // Bug#15: the data-protection key ring that signs and encrypts the time-limited READ grant which lets
    // header-less browser fetches (an <iframe src>, an <img src>, a relative <link> inside a rendered
    // workspace page) address the raw workspace route. The grant SERVICE and its principal source are
    // registered by AddSampleIdentity above, because under Identity:Enforce the grant is a credential; what
    // is configured here is the deployment half.
    //
    // SetApplicationName pins the key-ring isolation purpose, so it does not silently change with the entry
    // assembly name and invalidate every outstanding grant. IMPORTANT for anything containerised or scaled
    // out: with no PersistKeysTo… configured, keys live in the local profile (or in memory when there is no
    // profile), so each replica has its own ring and every restart invalidates cached grants for up to
    // WorkspaceGrantRefreshMargin short of the full lifetime — the client re-mints on the next open, so the
    // symptom is a burst of 401s on subresources rather than an outage, but a real deployment should
    // configure PersistKeysToFileSystem/AzureBlobStorage plus ProtectKeysWith….
    _ = builder.Services.AddDataProtection().SetApplicationName("LmStreaming.Sample");

    // The operator secret is set through a flat env var for the same reason the S2S inbound secret
    // is: the standard env-var provider maps only `Identity__OperatorSecret` into that section key,
    // and operators reach for the flat name.
    var operatorSecret = Environment.GetEnvironmentVariable(OperatorSecretAuthAttribute.SecretEnvironmentVariable);
    if (!string.IsNullOrWhiteSpace(operatorSecret))
    {
        _ = builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { [OperatorSecretAuthAttribute.SecretConfigKey] = operatorSecret }
        );
    }

    // Raise the request-body ceiling so the file browser's multipart upload (WI #195) can carry a file of
    // exactly MaxFileBytes (64 MiB) plus a fixed 8 KiB framing allowance. The exact inclusive per-file cap
    // is enforced in FileBrowserController against both the declared and observed bytes.
    _ = builder.WebHost.ConfigureKestrel(o =>
        o.Limits.MaxRequestBodySize = LmStreaming.Sample.FileBrowser.FileBrowserLimits.MaxUploadRequestBytes
    );
    _ = builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
        o.MultipartBodyLengthLimit = LmStreaming.Sample.FileBrowser.FileBrowserLimits.MaxUploadRequestBytes
    );

    // Add Vite services for frontend integration. The dev-server port is configurable via
    // VITE_DEV_PORT so an isolated instance can run alongside another without colliding on 5173
    // (the paired vite.config.ts reads the same env var). Defaults to 5173.
    var viteDevPort = ushort.TryParse(Environment.GetEnvironmentVariable("VITE_DEV_PORT"), out var parsedVitePort)
        ? parsedVitePort
        : (ushort)5173;
    _ = builder.Services.AddViteServices(options =>
    {
        options.Base = "/dist/";
        options.Server.AutoRun = ResolveViteAutoRun();
        options.Server.PackageDirectory = "ClientApp";
        options.Server.Port = viteDevPort;
    });

    var providerMode = Environment.GetEnvironmentVariable("LM_PROVIDER_MODE") ?? "test";
    var codexMcpPort = ResolveCodexMcpPort();
    Environment.SetEnvironmentVariable("CODEX_MCP_PORT_EFFECTIVE", codexMcpPort.ToString());

    // Provider registry — single source of truth for which providers the client can pick
    // and what the per-process default is. Read once at startup; shared via DI singleton.
    _ = builder.Services.AddSingleton<IFileSystemProbe, FileSystemProbe>();

    // Side-table so the read-only /subagents endpoint + sub-agent WebSocket can surface a conversation's
    // StartWorkflowAgent runs (isolated controller loops, owned by a per-conversation WorkflowManager the
    // agent loop can't reference) as center-pane tabs. Its durable index is capped by the configured
    // retention (AgentCollaboration:MaxPersistedHierarchyEntries) — the index never deletes a row a live
    // snapshot dropped, so the ceiling is what keeps a long-lived conversation's file from growing forever.
    _ = builder.Services.AddSingleton(sp => new WorkflowRunRegistry(
        Path.Combine(AppContext.BaseDirectory, "workflow-index"),
        sp.GetRequiredService<AgentCollaborationHostOptions>().MaxPersistedHierarchyEntries,
        sp.GetRequiredService<ILogger<WorkflowRunRegistry>>()
    ));

    // Process-lifetime cache of the persisted Agent-tool child roster AgentHierarchyService's cold path
    // recovers per conversation (PRRT_kwDOOPysWM6V1mjj) — shared across every AgentHierarchyService
    // instance built for a request or a spawned agent's transcript tool, both of which construct that
    // service fresh rather than resolving it from DI. Bounded by the same retention knob as
    // WorkflowRunRegistry above (AgentCollaboration:MaxPersistedHierarchyEntries) — reusing it here keeps
    // this cache's own distinct-conversation ceiling configurable without adding a second knob for the
    // same "how many conversations should this process remember" question. See
    // SubAgentScanCoverageCache's own remarks for the owner-keyed invalidation and eviction policy.
    _ = builder.Services.AddSingleton(sp => new SubAgentScanCoverageCache(
        sp.GetRequiredService<AgentCollaborationHostOptions>().MaxPersistedHierarchyEntries
    ));

    // Per-root memory of the persisted DESCENDANT graph (issue #251) — a different question from the
    // direct-child roster above, and deliberately a different cache; see ConversationDescendantScanner's
    // remarks for why reusing SubAgentScanCoverageCache here would be a correctness bug.
    _ = builder.Services.AddSingleton(sp => new ConversationDescendantScanner(
        sp.GetRequiredService<IConversationStore>(),
        sp.GetRequiredService<ILogger<ConversationDescendantScanner>>(),
        sp.GetRequiredService<AgentCollaborationHostOptions>().MaxPersistedHierarchyEntries
    ));

    // Mirror every conversation into its own workspace as JSONL (issue #251). Always on: a conversation
    // with no workspace bound resolves no sandbox session, so its flush is a no-op and costs nothing.
    // The pool is reached through a lookup delegate rather than injected — the pool's own registration
    // resolves this singleton, so a direct dependency would close a DI construction cycle. The delegate
    // only runs when a subscription ends, long after both singletons exist.
    // Transcript retention (ADR 0021-transcript-retention-is-opt-in) is off unless
    // TranscriptMirror:RetentionDays is a positive whole number; unset or zero, every transcript is kept, as
    // ADR 0011-workspace-transcript-files decided. A value that is not a whole number leaves it off rather than
    // stopping the host, and warns once the host's logger exists (after Build). Registered only when on, so the
    // mirror's lookup finds none. It stops taking work when the host starts stopping, before the hosted services
    // stop, a gateway this host spawned among them.
    var transcriptRetentionSettingInvalid = !WorkspaceTranscriptRetention.TryParseRetentionDays(
        builder.Configuration[WorkspaceTranscriptRetention.RetentionDaysKey],
        out var transcriptRetentionDays
    );
    if (transcriptRetentionDays > 0)
    {
        _ = builder.Services.AddSingleton(sp => new WorkspaceTranscriptRetention(
            sp.GetRequiredService<IWorkspaceFileBrowser>(),
            transcriptRetentionDays,
            sp.GetRequiredService<ILogger<WorkspaceTranscriptRetention>>(),
            hostStopping: sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping
        ));
    }

    _ = builder.Services.AddSingleton(sp => new WorkspaceTranscriptMirror(
        threadId => sp.GetRequiredService<MultiTurnAgentPool>().TryGet(threadId, out var agent) ? agent : null,
        sp.GetRequiredService<IConversationStore>(),
        sp.GetRequiredService<IWorkspaceFileBrowser>(),
        sp.GetRequiredService<ConversationDescendantScanner>(),
        sp.GetRequiredService<ILoggerFactory>(),
        retention: sp.GetService<WorkspaceTranscriptRetention>()
    ));

    // Mock provider host: eagerly-started in-process Kestrel app that the *-mock providers
    // point at. Singleton-as-IHostedService so it boots in Host.StartAsync; the registry
    // dependency below reads its IsRunning flag for availability gating.
    _ = builder.Services.AddSingleton<MockProviderHostLifetime>();
    _ = builder.Services.AddHostedService(sp => sp.GetRequiredService<MockProviderHostLifetime>());

    // Discover the GitHub Copilot model catalog once at startup and register the provider
    // registry from it. Discovery reuses the developer's existing Copilot/gh login; when no token
    // resolves or the /models call fails, DiscoverCopilotModels returns an empty list and the
    // registry simply exposes no Copilot models (the app still boots with the direct/CLI/test
    // providers). Resolved eagerly here (sync-over-async on the no-SynchronizationContext startup
    // path) so the registry — used on the request hot path — stays synchronous.
    _ = builder.Services.AddSingleton(sp =>
    {
        var probe = sp.GetRequiredService<IFileSystemProbe>();
        var mockHost = sp.GetRequiredService<MockProviderHostLifetime>();
        var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
        var copilotModels = DiscoverCopilotModels(loggerFactory);
        var anthropicCompatModels = AnthropicCompatProviders.DiscoverFromEnv(loggerFactory);
        return new ProviderRegistry(copilotModels, probe, mockHost, anthropicCompatModels);
    });

    // Register the FunctionRegistry with sample tools
    _ = builder.Services.AddSingleton(sp =>
    {
        var registry = new FunctionRegistry();
        _ = registry.AddFunctionsFromType(typeof(SampleTools));
        return registry;
    });

    // Sandbox MCP gateway integration (Workspace Agent mode). The gateway lifetime boots eagerly
    // as a hosted service but is non-fatal: when the gateway is not configured/available the app
    // still starts for all other modes; the hard failure surfaces only when Workspace Agent mode
    // actually tries to create a sandbox session.
    var sandboxOptions = DefaultWorkspaceLeafWhenUnset(
        builder.Configuration.GetSection(SandboxGatewayOptions.SectionName).Get<SandboxGatewayOptions>()
            ?? new SandboxGatewayOptions()
    );

    // An unattended host (the compaction eval runner) turns the browser-hosted question tool off so a
    // run can never park on a question nobody will answer. Default true keeps the interactive UI as is.
    var askUserQuestionToolEnabled = builder.Configuration.GetValue("ClientTools:AskUserQuestion", true);

    // Fail closed on a bad egress policy. Every configured rule widens a default-deny boundary and
    // every configured provider is a credential-injection point, so a malformed entry must stop the
    // host at startup rather than surface as a confusing gateway rejection on the first sandbox
    // session. The aggregated message names rules/providers/fields only — never a configured value.
    if (SandboxEgressPolicyCompiler.Validate(sandboxOptions) is { Count: > 0 } egressPolicyErrors)
    {
        throw new InvalidOperationException(
            $"Invalid {SandboxGatewayOptions.SectionName} egress policy:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, egressPolicyErrors.Select(e => "  - " + e))
        );
    }

    // Fail-fast sandbox credential validation (issue #153 M1). A configured-but-malformed key (bad
    // base64 / too short) is almost certainly a copy-paste/config mistake, so surface it as an
    // actionable startup error instead of a confusing 401 on the first sandbox request later. When
    // no key is configured at all this is the keyless AUTH_ENFORCE=off dev path: warn once and fall
    // back to an id-only credential (the empty key is omitted from headers by AddSandboxAuthHeaders).
    SandboxCredential sandboxCredential;
    try
    {
        var resolvedSandboxCredential = SandboxCredential.FromOptions(sandboxOptions);
        if (resolvedSandboxCredential is null)
        {
            Log.Warning(
                "No sandbox app key configured (SandboxGateway:AppKey); requests to the sandbox "
                    + "gateway will be unauthenticated for app id '{AppId}' — AUTH_ENFORCE must be "
                    + "off on the gateway for this to work.",
                sandboxOptions.AppId
            );
            sandboxCredential = new SandboxCredential(sandboxOptions.AppId, sandboxOptions.AppKey ?? string.Empty);
        }
        else
        {
            sandboxCredential = resolvedSandboxCredential.Value;
        }
    }
    catch (ArgumentException ex)
    {
        throw new InvalidOperationException(
            $"Sandbox gateway app key is invalid for app '{sandboxOptions.AppId}' "
                + "(SandboxGateway:AppKey) — fix the configured key (or unset it to run keyless "
                + $"while AUTH_ENFORCE=off) and restart. Detail: {ex.Message}",
            ex
        );
    }

    if (sandboxOptions.ValidateCredentialOnStartup)
    {
        // TODO(#153 M6): optional startup credential probe. Once SandboxSessionRegistry is
        // constructed (below) and the gateway hosted service is up, best-effort create+destroy a
        // throwaway session under a dedicated workspace id to catch a rejected-but-well-formed key
        // at boot, logging success/failure NON-FATALLY. Deferred here: it needs the registry built
        // first (which itself depends on SandboxGatewayLifetime) plus a throwaway workspace id that
        // can't collide with the "default" workspace's session — more plumbing than fits at this
        // call site.
        Log.Information(
            "SandboxGateway:ValidateCredentialOnStartup is set, but the startup credential probe is "
                + "not yet wired (see TODO(#153 M6)); a rejected key still only surfaces on first use."
        );
    }

    _ = builder.Services.AddSingleton(sandboxOptions);
    var workspaceCatalogIdentity = GatewayWorkspaceCatalogIdentity.Create(sandboxOptions.BaseUrl, sandboxOptions.AppId);
    _ = builder.Services.AddSingleton(workspaceCatalogIdentity);

    // Every gateway-bound HttpClient gets the per-app bearer handler (ADR 0029) so its REST calls carry
    // X-Sbx-App-Id/X-Sbx-App-Key under an AUTH_ENFORCE gateway. No-op when no AppKey is configured, so an
    // unenforced gateway is unaffected.
    HttpClient GatewayHttpClient(TimeSpan? timeout = null)
    {
        // AllowAutoRedirect=false is a security precondition of the Sandbox SDK's borrowed-client
        // contract: the SDK authenticates with custom X-Sbx-* headers, which .NET's auto-redirect
        // logic would re-send to a redirect target (it only strips the standard Authorization header).
        // The per-credential SandboxClient instances the registry builds forward onto this shared
        // client, so disabling it here closes that leak for the whole gateway transport.
        var client = new HttpClient(
            new GatewayAuthHandler(sandboxOptions.AppId, sandboxOptions.AppKey)
            {
                InnerHandler = new HttpClientHandler { AllowAutoRedirect = false },
            }
        );
        if (timeout is { } t)
        {
            client.Timeout = t;
        }

        return client;
    }

    _ = builder.Services.AddSingleton(sp => new SandboxGatewayLifetime(
        sandboxOptions,
        sp.GetRequiredService<ILogger<SandboxGatewayLifetime>>(),
        GatewayHttpClient()
    ));
    _ = builder.Services.AddHostedService(sp => sp.GetRequiredService<SandboxGatewayLifetime>());

    // Read-only marketplace catalog proxy (GET /api/marketplaces). Best-effort: it never spawns the
    // gateway, so the controller degrades to 503 when it's offline. Registered as an interface so
    // tests/E2E swap in a fake.
    _ = builder.Services.AddSingleton<IMarketplaceCatalogClient>(sp => new MarketplaceCatalogClient(
        sandboxOptions,
        // Browses still give up after 10 s (the client's browse timeout). The transport allows 5 min
        // so the compatibility check can let a cold gateway finish its catalog build: 47-152 s was
        // observed, and a 10 s transport cancelled every build, so the catalog never warmed.
        GatewayHttpClient(TimeSpan.FromMinutes(5)),
        sp.GetRequiredService<ILogger<MarketplaceCatalogClient>>()
    ));
    _ = builder.Services.AddSingleton<WorkspaceCatalogCompatibilityService>();
    // This app's git marketplaces (api/marketplaces/app). Registering clones before answering, so the
    // timeout is longer than the catalog's.
    _ = builder.Services.AddSingleton<IAppMarketplaceClient>(_ => new AppMarketplaceClient(
        sandboxOptions,
        GatewayHttpClient(TimeSpan.FromSeconds(120))
    ));
    // Workspace backups for the conversation inspector (gateway v0.1.16 /api/v1/backup/*).
    _ = builder.Services.AddSingleton(sp => new SandboxWorkspaceBackup(
        sandboxOptions,
        sp.GetRequiredService<IWorkspaceStore>(),
        GatewayHttpClient()
    ));

    // OAuth auth-provider services (GitHub + Azure DevOps token injection for sandbox egress).
    var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
    _ = builder.Services.AddSingleton(authOptions);
    var oauthTokenDir = string.IsNullOrWhiteSpace(authOptions.TokenStoreDir)
        ? Path.Combine(AppContext.BaseDirectory, "oauth-tokens")
        : authOptions.TokenStoreDir;
    _ = builder.Services.AddSingleton(sp => new SessionSecretStore(
        Path.Combine(oauthTokenDir, "session-secrets"),
        sp.GetRequiredService<ILogger<SessionSecretStore>>()
    ));
    _ = builder.Services.AddSingleton<IOAuthTokenStore>(sp => new FileOAuthTokenStore(
        oauthTokenDir,
        sp.GetRequiredService<ILogger<FileOAuthTokenStore>>()
    ));
    // Predefined egress keys (issue #210): a runtime-managed registry of custom-header / OAuth
    // credentials the gateway injects on egress to user-specified hosts (managed via the Egress Auth
    // dialog / EgressKeysController). Persists under the same gitignored token dir; a dedicated
    // HttpClient drives the OAuth token-endpoint mint/refresh calls.
    _ = builder.Services.AddSingleton(sp => new PredefinedKeyRegistry(
        oauthTokenDir,
        sp.GetRequiredService<IOAuthTokenStore>(),
        new HttpClient(),
        sp.GetRequiredService<ILoggerFactory>()
    ));
    // Dual-register each provider: the concrete type is what the per-provider controller
    // (AdoAuthController / GitHubAuthController) takes in its ctor, while the IOAuthTokenProvider
    // alias keeps the enumerable-consuming callers (AuthWebhookController, OAuthTokenHydrator)
    // working unchanged. Concrete-first registration + alias-to-concrete means there's exactly one
    // singleton instance per provider.
    _ = builder.Services.AddSingleton(sp => new GitHubOAuthProvider(
        authOptions.Github,
        sp.GetRequiredService<IOAuthTokenStore>(),
        new HttpClient(),
        sp.GetRequiredService<ILogger<GitHubOAuthProvider>>()
    ));
    _ = builder.Services.AddSingleton<IOAuthTokenProvider>(sp => sp.GetRequiredService<GitHubOAuthProvider>());

    _ = builder.Services.AddSingleton(sp => new AdoOAuthProvider(
        authOptions.Ado,
        Path.Combine(oauthTokenDir, "msal-ado.bin"),
        sp.GetRequiredService<ILogger<AdoOAuthProvider>>()
    ));
    _ = builder.Services.AddSingleton<IOAuthTokenProvider>(sp => sp.GetRequiredService<AdoOAuthProvider>());

    _ = builder.Services.AddSingleton(sp => new M365OAuthProvider(
        authOptions.M365,
        authOptions.Webhook.CallbackBaseUrl,
        Path.Combine(oauthTokenDir, "msal-m365.bin"),
        sp.GetRequiredService<ILogger<M365OAuthProvider>>()
    ));
    _ = builder.Services.AddSingleton<IOAuthTokenProvider>(sp => sp.GetRequiredService<M365OAuthProvider>());

    // Restore persisted sign-in state at startup so the status API/UI reflects a prior run's sign-in
    // (token injection always reads the store directly, but the surfaced status was in-memory only).
    _ = builder.Services.AddHostedService<OAuthTokenHydrator>();

    // Deferred auth: not-signed-in webhook calls are held while connected chat clients are
    // prompted (auth_required WebSocket frame) to sign in interactively. The webhook resolves the
    // hold through the deferred-interactive policy (the daemon swaps in a fail-fast policy instead).
    _ = builder.Services.AddSingleton<IAuthEventNotifier, WebSocketAuthEventNotifier>();
    _ = builder.Services.AddSingleton<PendingAuthCoordinator>();
    _ = builder.Services.AddSingleton<IAuthResolutionPolicy, DeferredInteractiveAuthPolicy>();

    // Auth-webhook forwarding: in addition to the WS-facing auth_required/completed/denied
    // broadcast above, forward the same lifecycle to whichever thread in the session registered a
    // webhook URL via ConversationsController.Provision (headless REST callers have no WebSocket to
    // listen on). Depends on SandboxSessionRegistry/IConversationStore, registered below/above.
    _ = builder.Services.AddSingleton<IAuthWebhookForwarder>(sp => new SandboxAuthWebhookForwarder(
        sp.GetRequiredService<SandboxSessionRegistry>(),
        sp.GetRequiredService<IConversationStore>(),
        new HttpClient { Timeout = TimeSpan.FromSeconds(3) },
        sp.GetRequiredService<ILogger<SandboxAuthWebhookForwarder>>()
    ));

    _ = builder.Services.AddSingleton(sp => new SandboxSessionRegistry(
        sp.GetRequiredService<SandboxGatewayLifetime>(),
        sandboxOptions,
        sp.GetRequiredService<ILogger<SandboxSessionRegistry>>(),
        // Bounds EACH gateway call (version probe, create, destroy); the create-POST runs sync-over-async
        // inside the agent factory, so it must stay finite. 30s was too short: with ~50 sandboxes on a
        // loaded Docker host, creates took 10-30s and longer, and 146 of 351 Reviewd sends in 85 min hit
        // the 30s cut-off. A cut-off create answers 503, and the runner's retry starts another create.
        // A cold build makes several such calls, so this does not bound a caller's wait. A REST turn's wait for
        // its agent, from the start of agent resolution (handoff, build, refresh, env reconcile), is bounded by
        // ConversationsController.AgentResolutionBudget. The turn's local store work around that wait,
        // mode/provider switches and the WebSocket path are not.
        GatewayHttpClient(SandboxSessionTransportBudget),
        authOptions,
        sp.GetRequiredService<SessionSecretStore>(),
        sp.GetRequiredService<PredefinedKeyRegistry>(),
        // Same bundle instance the agent pool resolves (see the hostLifecycleServices note below), so
        // the registry's SandboxCreated events share the pool's producer epoch and sequence stream. A
        // second bundle here would mint a second epoch, and a subscriber would read the interleaving
        // as "the producer restarted" every time a session was created. Null unless a Lifecycle flag
        // is set, in which case the registry falls back to MultiTurnLifecycleServices.Disabled and
        // publishes nothing — the pre-#227 behavior.
        sp.GetService<MultiTurnLifecycleServices>(),
        // Re-reads the workspace when a session has to be RECREATED (gateway 404). The ref an agent
        // captured at build time can be arbitrarily stale; without this the recreate resurrects the
        // marketplaces/plugins the workspace had back then and the user's edit looks discarded.
        // Resolved lazily inside the callback because IWorkspaceStore is registered further down.
        async (workspaceId, ct) =>
        {
            var workspace = await sp.GetRequiredService<IWorkspaceStore>()
                .GetAsync(workspaceId, ct)
                .ConfigureAwait(false);
            return workspace is null ? null : BuildWorkspaceRef(workspaceId, workspace);
        },
        // Each conversation's dedicated sandboxes, kept in its metadata: a restart reuses them and a conversation
        // delete reaches them all.
        ownedSandboxes: sp.GetRequiredService<ConversationOwnedSandboxes>()
    ));
    _ = builder.Services.AddSingleton(sp => new ConversationOwnedSandboxes(
        sp.GetRequiredService<IConversationStore>()
    ));

    // The registry also implements the narrow file-browser surface the FileBrowserController depends on
    // (WI #195): non-creating session resolution + credentialed workspace file ops.
    _ = builder.Services.AddSingleton<IWorkspaceFileBrowser>(sp => sp.GetRequiredService<SandboxSessionRegistry>());

    _ = builder.Services.AddSingleton(sp =>
        SubAgentIntelligenceOptions.Load(
            builder.Configuration,
            sp.GetRequiredService<ILogger<SubAgentIntelligenceOptions>>()
        )
    );
    _ = builder.Services.AddSingleton<SubAgentModelResolver>();

    // Workspace sub-agent discovery. The loader asks the gateway what it has discovered in
    // the session's workspace (sub-agent markdown files under .claude/agents/, etc.) and maps
    // them into SubAgentTemplate so they show up as spawnable types in the Agent tool catalog.
    _ = builder.Services.AddSingleton(sp => new WorkspaceSubAgentLoader(
        sp.GetRequiredService<SandboxSessionRegistry>(),
        sp.GetRequiredService<ILogger<WorkspaceSubAgentLoader>>(),
        sp.GetRequiredService<SubAgentModelResolver>()
    ));

    // Marketplace sub-agent bridge. Maps the agents the UI's marketplace browser lists (the
    // gateway's read-only catalog) into spawnable templates, filling any gap left by workspace
    // file-discovery so a browsable marketplace agent is also a usable Agent tool subagent_type.
    _ = builder.Services.AddSingleton<MarketplaceSubAgentLoader>();

    // Sandbox context-file (CLAUDE.md / AGENTS.md) injection. The formatter owns the
    // <context-discovery> wrapper tag shared by the boot-time system prompt and the mid-session
    // user-turn injection; the injector wires gateway webhook deliveries into every live agent
    // thread bound to the same sandbox session.
    // Bind the routing options FIRST (default-off) so the injector resolves them from DI. Off ⇒
    // discovery behaves byte-identically to today; on ⇒ a context_file carrying an agent_id is
    // routed to the opening sub-agent (cf. #187/#198).
    var contextDiscoveryOptions =
        builder.Configuration.GetSection(ContextDiscoveryOptions.SectionName).Get<ContextDiscoveryOptions>()
        ?? new ContextDiscoveryOptions();
    _ = builder.Services.AddSingleton(contextDiscoveryOptions);
    _ = builder.Services.AddSingleton<ContextDiscoveryFormatter>();
    _ = builder.Services.AddSingleton<ContextDiscoveryInjector>();
    // One discovery-batch applier for both receivers: the legacy discovery webhook and the unified
    // sandbox webhook (Auth:Webhook:UseSandboxWebhook), which also delivers task_completed.
    _ = builder.Services.AddSingleton<ContextDiscoveryBatchHandler>();
    _ = builder.Services.AddSingleton<SandboxTaskCompletionNotifier>();
    _ = builder.Services.AddSingleton<SandboxMcpAuthService>();
    // Tracks received discovery webhooks per session for GET /api/diagnostics/context-discovery,
    // so an operator can confirm discoveries are actually arriving (vs. silently lost to an
    // unreachable callback host).
    _ = builder.Services.AddSingleton<ContextDiscoveryDiagnostics>();

    // Hierarchy-wide agent collaboration (#244). Whether it is ON is decided per chat mode at
    // conversation construction (see CollaborationDefaultsOnForMode). When collaboration resolves ON,
    // validate its limits here so a bad limit or unknown transcript mode fails this boot rather than the
    // first spawn of a later conversation. An explicit Enabled: false bypasses those unused limits; they
    // are validated on the boot where collaboration is enabled.
    var collaborationHostOptions =
        builder.Configuration.GetSection(AgentCollaborationHostOptions.SectionName).Get<AgentCollaborationHostOptions>()
        ?? new AgentCollaborationHostOptions();
    _ = collaborationHostOptions.ResolveForMode(defaultEnabled: true);
    _ = builder.Services.AddSingleton(collaborationHostOptions);

    // Codex MCP server: registered unconditionally but started lazily, so non-codex boots
    // don't pay the startup cost and so the codex provider stays selectable from the
    // dropdown regardless of LM_PROVIDER_MODE.
    _ = builder.Services.AddSingleton<IFunctionProvider>(
        new TypeFunctionProvider(typeof(SampleTools), providerName: "SampleTools")
    );
    _ = builder.Services.AddMcpFunctionProviderServerLazy(options =>
    {
        options.Port = codexMcpPort;
        options.IncludeStatefulFunctions = true;
    });
    _ = builder.Services.AddSingleton<CodexMcpServerLifetime>();

    // Register the conversation store: SqliteConversationStore (fast appends, queryable by thread id)
    // wrapped in IndexedConversationStore (the parent-child hierarchy index). The same instance also
    // implements the IRunLedgerStore run-status ledger, so register it under both interfaces.
    // Why SQLite instead of the former FileConversationStore: the file store rewrote a thread's whole
    // messages.json on every append, so opening a long conversation got progressively slower; SQLite
    // inserts one row and indexes by thread_id. Streaming incrementals stay in memory (merged by the
    // pipeline); only finished messages are persisted.
    var conversationDbPath = builder.Configuration["LmStreaming:ConversationDbPath"];
    if (string.IsNullOrWhiteSpace(conversationDbPath))
    {
        conversationDbPath = Path.Combine(AppContext.BaseDirectory, "conversations.db");
    }
    // Microsoft.Data.Sqlite opens but does NOT create the database file's parent directory (unlike the
    // former FileConversationStore, which created its root in its constructor). A configured path whose
    // parent does not exist (a per-test temp dir, a fresh deploy) fails to open otherwise.
    // The former FileConversationStore lived in conversations/ beside the binaries, and an upgrade
    // carries that directory forward. Nothing imports it, so refuse to start over it unannounced.
    LegacyConversationStoreGuard.EnsureNoUnimportedStore(
        Path.Combine(AppContext.BaseDirectory, "conversations"),
        conversationDbPath,
        builder.Configuration.GetValue<bool>(LegacyConversationStoreGuard.AcknowledgeKey)
    );
    var conversationDbDir = Path.GetDirectoryName(Path.GetFullPath(conversationDbPath));
    if (!string.IsNullOrEmpty(conversationDbDir))
    {
        _ = Directory.CreateDirectory(conversationDbDir);
    }
    // IndexedConversationStore keeps its OWN parent-child hierarchy index in a JSON file; SQLite does
    // not replace it. Home it beside the database now that there is no conversations/ directory.
    var conversationIndexPath = Path.Combine(
        conversationDbDir ?? AppContext.BaseDirectory,
        "conversations.parent-child-index.json"
    );
    // Eight read connections; writes queue for one more of their own, so a write burst no longer takes them.
    _ = builder.Services.AddSingleton(sp => new SqliteConversationStoreLifetime(
        new SqliteConversationStore(
            conversationDbPath,
            sp.GetRequiredService<ILogger<SqliteConversationStore>>(),
            maxConnections: 8
        )
    ));
    _ = builder.Services.AddSingleton(sp => new IndexedConversationStore(
        sp.GetRequiredService<SqliteConversationStoreLifetime>().Store,
        conversationIndexPath
    ));
    _ = builder.Services.AddSingleton<IConversationStore>(sp => sp.GetRequiredService<IndexedConversationStore>());
    _ = builder.Services.AddSingleton<IRunLedgerStore>(sp => sp.GetRequiredService<IndexedConversationStore>());
    _ = builder.Services.AddHostedService(sp =>
        ActivatorUtilities.CreateInstance<SqliteWalCheckpointService>(sp, conversationDbPath)
    );

    // #145: durable notify-wait persistence. Register ONLY the (non-disposable) INotifyWaitStore and
    // construct its SqliteConnectionFactory INLINE — deliberately NOT as a separately-tracked
    // singleton. ISqliteConnectionFactory is IAsyncDisposable-only; a container-tracked
    // IAsyncDisposable-only singleton makes ServiceProvider.Dispose() (synchronous) throw
    // "only implements IAsyncDisposable". The sample host is torn down synchronously in tests
    // (BrowserWebAppFactory calls IHost.Dispose()), so tracking the factory would regress every E2E
    // test that creates an agent. The factory OBJECT itself only holds SemaphoreSlims (no OS handle)
    // and is reclaimed by GC at process end; the real cost of never disposing it is that the
    // PROCESS-WIDE Microsoft.Data.Sqlite connection pool — not owned by this object — stays populated
    // with live WAL connections (this factory sets Pooling=true + Cache=Shared and runs
    // PRAGMA journal_mode=WAL), each an open OS file handle plus its -wal/-shm sidecars, until the
    // process exits or SqliteConnection.ClearAllPools() is called. Acceptable here ONLY because this
    // path is test-mode-gated and the tests clear the pool in their finally. FOLLOW-UP (#161): before
    // flipping the real-provider gate, register real async disposal (e.g.
    // IHostApplicationLifetime.ApplicationStopped -> SqliteConnection.ClearAllPools()) so the pooled
    // WAL handles are released deterministically instead of lingering to process exit.
    // Configurable path (default a sibling of the conversations/ folder) mirrors
    // CodeReviewDaemon.Sample's CodeReviewDaemon:DatabasePath so a WebApplicationFactory test can
    // UseSetting an isolated file.
    // NOTE (intentional): SqliteNotifyWaitStore self-initializes via the shared SqliteSchemaInitializer,
    // which also creates currently-unused sibling tables (messages/thread_metadata/run_ledger/
    // accepted_inputs) in this db file — accepted to reuse shared infra rather than fork a
    // notify-only initializer.
    // KNOWN LIMITATION (#145, accepted): notify_waits rows for threads that are never reopened after a
    // restart are never pruned (restore/cleanup only runs when that thread's loop is reconstructed).
    // Acceptable for a sample app; no pruning logic added.
    var notifyWaitDbPath = builder.Configuration["LmStreaming:NotifyWaitDbPath"];
    if (string.IsNullOrWhiteSpace(notifyWaitDbPath))
    {
        notifyWaitDbPath = Path.Combine(AppContext.BaseDirectory, "notify-waits.db");
    }
    _ = builder.Services.AddSingleton<INotifyWaitStore>(_ => new SqliteNotifyWaitStore(
        new SqliteConnectionFactory(notifyWaitDbPath)
    ));

    // The REST status resolver (ConversationsController dependency) reads the conversation store plus
    // its run ledger. Resolve the ledger from the registered IConversationStore so a test host that
    // swaps the store (see BrowserWebAppFactory) keeps both halves pointing at the same instance —
    // without this registration the controller cannot be activated and every REST endpoint 500s.
    _ = builder.Services.AddSingleton(sp =>
    {
        var store = sp.GetRequiredService<IConversationStore>();
        var ledger = store as IRunLedgerStore ?? sp.GetRequiredService<IRunLedgerStore>();
        return new ConversationStatusResolver(store, ledger);
    });

    // Register the FileChatModeStore for chat mode persistence
    var chatModesPath = Path.Combine(AppContext.BaseDirectory, "chat-modes");
    _ = builder.Services.AddSingleton<IChatModeStore>(new FileChatModeStore(chatModesPath));

    // Scope workspace metadata to the active gateway URL + process AppId. The ambiguous legacy
    // flat catalog is archived once and never assigned to the currently configured gateway.
    var workspaceCatalogRoot = Path.Combine(AppContext.BaseDirectory, "workspaces");
    var workspaceCatalogResolution = new GatewayWorkspaceCatalogResolver()
        .ResolveAsync(workspaceCatalogRoot, workspaceCatalogIdentity)
        .GetAwaiter()
        .GetResult();
    Log.Information(
        "Workspace catalog scoped to gateway {GatewayBaseUrl}, app {AppId}, key {CatalogKeyPrefix}, path {CatalogPath}; legacy archive {LegacyArchive}",
        workspaceCatalogIdentity.CanonicalBaseUrl,
        workspaceCatalogIdentity.AppId,
        workspaceCatalogIdentity.CatalogKey[..12],
        workspaceCatalogResolution.CatalogDirectory,
        workspaceCatalogResolution.LegacyArchivePath ?? "(none)"
    );
    var defaultWorkspaceLeaf = sandboxOptions.ResolveWorkspace().Leaf;
    _ = builder.Services.AddSingleton<IWorkspaceStore>(
        new FileWorkspaceStore(workspaceCatalogResolution.CatalogDirectory, defaultWorkspaceLeaf)
    );

    // Register built-in (server-side) tool definitions for the tools API. The list is
    // computed for the boot default so the global tools API stays stable; per-conversation
    // built-in tools are derived from the resolved provider id at agent-creation time.
    var builtInTools = GetBuiltInToolsForProvider(providerMode);
    var builtInToolDefinitions =
        builtInTools
            ?.OfType<AnthropicBuiltInTool>()
            .Select(t => new ToolDefinition { Name = t.Name, Description = $"Server-side {t.Name} tool ({t.Type})" })
            .ToList()
        ?? [];
    _ = builder.Services.AddSingleton<IReadOnlyList<ToolDefinition>>(builtInToolDefinitions);

    // The catalog the Modes editor lists. Assembled from the same sources the agent factory wires
    // from, so what a mode can select matches what a conversation actually gets. Registered here,
    // after the built-in definitions it depends on.
    _ = builder.Services.AddSingleton<ISandboxToolCatalogProbe, SandboxToolCatalogProbe>();
    _ = builder.Services.AddSingleton<IToolCatalog, ToolCatalog>();

    // Register the provider agent factory (multi-provider support via LM_PROVIDER_MODE env var)
    Log.Information("LM Provider Mode: {ProviderMode}", providerMode);

    // Test-mode DI seam: default implementation is behavior-preserving. E2E tests can
    // replace this via ConfigureTestServices to inject scripted SSE responders and
    // sub-agent templates without touching any real-provider code path.
    builder.Services.TryAddSingleton<ITestAgentBuilder, DefaultTestAgentBuilder>();
    builder.Services.TryAddSingleton(TimeProvider.System);

    // Provider id → IStreamingAgent. Receives the per-conversation provider id resolved
    // by the pool (request → persisted → default), so this factory does not know about
    // LM_PROVIDER_MODE — it just dispatches by id.
    // Provider HTTP retry policy (#930 P1 item 1): one instance from LmStreaming:ProviderRetry, handed to
    // every provider client below. No section keeps RetryOptions.Default.
    builder.Services.TryAddSingleton(sp => ProviderRetrySettings.Bind(sp.GetRequiredService<IConfiguration>()));

    // Builds the agent for a discovered Copilot model. It is a service only so a test can swap in a fake
    // and check, offline, that the reasoning-replay switch (#769) reaches the agent from both places that
    // build one. The default is the same static method both places called before.
    builder.Services.TryAddSingleton<CopilotModelAgentFactory>(CreateCopilotModelAgent);

    _ = builder.Services.AddSingleton<Func<string, IStreamingAgent>>(sp =>
        providerId =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var retryOptions = sp.GetRequiredService<RetryOptions>();

            // Discovered Copilot models route by their transport (Anthropic Messages vs OpenAI
            // Responses); everything else is a fixed provider handled by the switch below.
            if (sp.GetRequiredService<ProviderRegistry>().TryGetCopilotModel(providerId, out var copilotModel))
            {
                return sp.GetRequiredService<CopilotModelAgentFactory>()(
                    copilotModel,
                    loggerFactory,
                    retryOptions,
                    ReasoningReplaySettings.IsOn(sp.GetRequiredService<IConfiguration>(), providerId)
                );
            }

            // Discovered Anthropic-compatible provider-family models (e.g. DeepSeek) route through the
            // same AnthropicClient/AnthropicAgent pairing as the "anthropic" provider, but with the
            // family's own base URL/API key instead of fixed env vars.
            if (sp.GetRequiredService<ProviderRegistry>().TryGetAnthropicCompatModel(providerId, out var compatModel))
            {
                return CreateAnthropicCompatAgent(compatModel, loggerFactory, retryOptions);
            }

            return providerId.ToLowerInvariant() switch
            {
                "openai" => CreateOpenAiAgent(loggerFactory, retryOptions),
                "anthropic" => CreateAnthropicAgent(loggerFactory, retryOptions),
                "test-anthropic" => CreateAnthropicTestAgent(
                    loggerFactory,
                    sp.GetRequiredService<ITestAgentBuilder>(),
                    retryOptions
                ),
                "test" => CreateTestAgent(loggerFactory, sp.GetRequiredService<ITestAgentBuilder>(), retryOptions),
                _ => throw new ProviderUnavailableException(
                    providerId,
                    "no IStreamingAgent factory is registered for this provider"
                ),
            };
        }
    );

    // Read LlmQueryMcp config for books/question MCP servers
    var llmQueryMcpBaseUrl = builder.Configuration["LlmQueryMcp:BaseUrl"];
    var llmQueryMcpExamType = builder.Configuration["LlmQueryMcp:ExamType"] ?? "NeetPG";

    // Per-subscriber output-channel capacity for the pooled agents. Unset (the shipped default) keeps
    // MultiTurnAgentBase's own default of 1000, so production delivery is unchanged; a host may shrink
    // it to reproduce the slow-consumer drop path deterministically (a browser E2E scenario does
    // exactly that, since a full channel â€” not a timeout â€” is what evicts a lagging subscriber).
    const int defaultOutputChannelCapacity = 1000;
    var outputChannelCapacity =
        int.TryParse(builder.Configuration["LmStreaming:OutputChannelCapacity"], out var configuredCapacity)
        && configuredCapacity > 0
            ? configuredCapacity
            : defaultOutputChannelCapacity;

    // Register the MultiTurnAgentPool with provider- and mode-aware factory
    // Public-cost pricing (#328/#378). This host is where a cost is actually stamped — the review daemon
    // runs no loop of its own and drives every review into a conversation here — so the catalog the
    // UsageLedger resolves against has to be composed and registered by THIS process. See PricingCatalog
    // for the configuration shape and docs/features/public-pricing-catalog.md for which rates are shipped
    // (cited public list prices only, #682; the source varies by model) and which are unpriced.
    _ = builder.Services.AddConfiguredPricing(builder.Configuration);

    // #721: the Compaction section, bound once for the process and shared by the pool's loops and the
    // conversations controller's manual-compaction capability.
    _ = builder.Services.AddSingleton(sp => CompactionHostSetup.BindOptions(sp.GetRequiredService<IConfiguration>()));

    // Read here so a bad value stops the host at startup, not each new sandbox chat.
    var toolOutputMaxInlineBytes = ToolOutputHostSetup.ReadMaxInlineBytes(builder.Configuration);

    // Experimental elapsed-time notice: bound once, handed to every root loop the pool builds. On by
    // default in this sample; see ElapsedTimeNoticeHostSetup.
    _ = builder.Services.AddSingleton(sp =>
        ElapsedTimeNoticeHostSetup.BindOptions(sp.GetRequiredService<IConfiguration>())
    );

    _ = builder.Services.AddSingleton(sp =>
    {
        var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
        var functionRegistry = sp.GetRequiredService<FunctionRegistry>();
        var agentFactory = sp.GetRequiredService<Func<string, IStreamingAgent>>();
        var conversationStore = sp.GetRequiredService<IConversationStore>();
        // #145: the durable notify-wait store is a process singleton (like conversationStore); captured
        // here so the inner per-thread agent factory can attach it to TriggerOptions (see the Build(...)
        // call site below). ThreadId is per-thread via context.ThreadId inside that factory.
        var notifyWaitStore = sp.GetRequiredService<INotifyWaitStore>();
        var providerRegistry = sp.GetRequiredService<ProviderRegistry>();
        // Conversation-wide usage cost (#196): resolves an estimated public cost per model when a rate is
        // configured under "Pricing:Models". The shipped section prices the API default ids and, at retail
        // list price, the Copilot ids the sample runs; an unlisted id resolves to null cost ("unavailable"),
        // while any model with a configured rate gets a category-complete estimate (#682).
        var pricingResolver = sp.GetRequiredService<IPricingResolver>();
        // #681: the same Pricing:Models entries may carry MaxContextTokens; AddConfiguredPricing registers this
        // resolver over that catalog, clamped to ContextWindow:MaxTokens (default 196K, which is also the window
        // of any model the catalog does not list). Null only for a container that never registered it.
        var capacityResolver = sp.GetService<IModelCapacityResolver>();
        // #721: Off (no section) builds no setup, so loops are constructed exactly as before; see
        // CompactionHostSetup for the test-profile knobs.
        var compactionOptions =
            sp.GetRequiredService<AchieveAi.LmDotnetTools.LmMultiTurn.Compaction.CompactionOptions>();
        var elapsedTimeNoticeOptions = sp.GetRequiredService<ElapsedTimeNoticeHostOptions>();
        var codexLifetime = sp.GetRequiredService<CodexMcpServerLifetime>();
        var mockHostLifetime = sp.GetRequiredService<MockProviderHostLifetime>();
        var sandboxRegistryForCleanup = sp.GetRequiredService<SandboxSessionRegistry>();
        var workflowRunRegistry = sp.GetRequiredService<WorkflowRunRegistry>();
        var descendantScanner = sp.GetRequiredService<ConversationDescendantScanner>();
        // Workspace transcript mirror (#251). Captured here so the per-thread factory below can attach
        // each agent it builds; eviction is wired into the pool's ThreadRemoved handler further down.
        var transcriptMirror = sp.GetRequiredService<WorkspaceTranscriptMirror>();
        // #1038: Transcript:MaxUnsavedRows is how many rows an agent lets wait for a store that has stopped
        // answering before it refuses new input. Absent, each agent keeps MultiTurnAgentBase's default. Set on the
        // root agents built below; every sub-agent, spawned or rebuilt, takes its parent's. Checked here so a bad
        // value fails the host at startup, not every conversation's agent as it is built.
        var maxUnsavedRows = sp.GetRequiredService<IConfiguration>().GetValue<int?>("Transcript:MaxUnsavedRows");
        if (maxUnsavedRows < 1)
        {
            throw new InvalidOperationException(
                $"Transcript:MaxUnsavedRows must be at least 1; it is {maxUnsavedRows}."
            );
        }

        // Lifecycle observation / tool approval (#227). Resolved once for the process — the bundle's
        // sequence allocator owns the producer epoch, and loops that share it share that epoch, which
        // is what lets a subscriber tell "producer restarted" from "events were lost". Handed to the
        // pool, which puts it on every AgentCreationContext; the per-thread factory below reads it
        // from there rather than closing over it, so the pool stays the single distributor. Registered
        // only when a Lifecycle flag is set, so on a default configuration this is null and every loop
        // falls back to MultiTurnLifecycleServices.Disabled — the sample behaves exactly as before.
        var hostLifecycleServices = sp.GetService<MultiTurnLifecycleServices>();

        // Web tools (WebFetch/WebSearch) fallback provider. Built ONCE for the process (this factory
        // runs once for the singleton pool) and shared across conversations — the provider owns a
        // single app-lifetime HttpClient. Invalid configuration degrades gracefully: we log the
        // errors and leave the provider null so the sample still boots without web tools.
        var webToolsOptions = WebToolsOptions.FromEnvironment();
        var webToolsErrors = webToolsOptions.Validate();
        JinaWebProvider? jinaWebProvider = null;
        if (
            webToolsErrors.Count == 0
            && string.Equals(webToolsOptions.Backend, "jina", StringComparison.OrdinalIgnoreCase)
        )
        {
            jinaWebProvider = new JinaWebProvider(webToolsOptions, loggerFactory.CreateLogger<JinaWebProvider>());
        }
        else if (webToolsErrors.Count > 0)
        {
            loggerFactory
                .CreateLogger<Program>()
                .LogWarning("Web tools disabled (invalid configuration): {Errors}", string.Join("; ", webToolsErrors));
        }

        // Best-effort disposal of an agent's owned resources (MCP clients) on a construction failure.
        // Shared by the branch that builds them and by the mirror-attach wrapper below, so both failure
        // paths dispose identically instead of one of them quietly leaking.
        static void DisposeOwnedResources(IReadOnlyList<IAsyncDisposable>? ownedResources)
        {
            if (ownedResources == null)
            {
                return;
            }

            foreach (var resource in ownedResources)
            {
                try
                {
                    resource.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch
                { /* ignore cleanup errors */
                }
            }
        }

        // Best-effort disposal of a provider agent built for a configuration that no loop took over.
        static void DisposeUnadoptedProviderAgent(IStreamingAgent? providerAgent)
        {
            try
            {
                if (providerAgent is IAsyncDisposable asyncDisposable)
                {
                    asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                else if (providerAgent is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch
            { /* ignore cleanup errors */
            }
        }

        // What one build registered outside its pool entry and must take back if it fails, keyed by the build's own
        // creation context. Today only a routing membership the build created: a refused build (say its sandbox tools
        // were not ready) pools no agent, and a session thread with no agent makes an ownerless task completion
        // ambiguous, so it is dropped.
        var failedBuildUndo = new ConditionalWeakTable<MultiTurnAgentPool.AgentCreationContext, Action>();

        // Start mirroring every conversation's messages into its workspace (#251).
        //
        // THIS WRAPPER IS THE ATTACH POINT, and it is a wrapper rather than a call inside the factory
        // on purpose. The factory below has seven construction branches, each ending in its own
        // `return`; an attach placed in one of them is invisible to the other six. That is exactly how
        // the CLI-backed providers (codex, claude, copilot and their three mocks) shipped unmirrored —
        // they return before reaching the attach, so their workspace conversations produced neither a
        // root transcript nor descendant files even though those loops all support SubscribeAsync.
        // Wrapping makes it structural: there is now exactly one place a result can leave this factory,
        // so an eighth provider cannot repeat the bug.
        //
        // Attaching here still happens after construction and before the agent is handed to the pool,
        // so no turn boundary can be missed. A mode switch builds a replacement agent for the same
        // threadId and re-attaches through this same path; the mirror swaps the subscription and keeps
        // the writer.
        //
        // It is also the one place a failed build passes, so it undoes what the factory registered outside the pool
        // entry before it could fail (see failedBuildUndo).
        Func<MultiTurnAgentPool.AgentCreationContext, MultiTurnAgentPool.AgentCreationResult> AttachingToMirror(
            Func<MultiTurnAgentPool.AgentCreationContext, MultiTurnAgentPool.AgentCreationResult> build
        ) =>
            context =>
            {
                MultiTurnAgentPool.AgentCreationResult result;
                try
                {
                    result = build(context);
                }
                catch
                {
                    if (failedBuildUndo.TryGetValue(context, out var undo))
                    {
                        undo();
                    }

                    throw;
                }

                // Set here, the one place every built agent passes, for the reason the attach below is.
                if (maxUnsavedRows is { } unsavedRowLimit && result.Agent is MultiTurnAgentBase rowLimitedAgent)
                {
                    rowLimitedAgent.MaxUnsavedRows = unsavedRowLimit;
                }

                try
                {
                    transcriptMirror.Attach(result.Agent);
                }
                catch
                {
                    // The construction branches dispose what they own when they throw; once one has
                    // returned, this wrapper is the only thing standing between a failed attach and a
                    // leaked MCP client, so it takes over that duty.
                    DisposeOwnedResources(result.OwnedResources);
                    if (failedBuildUndo.TryGetValue(context, out var undo))
                    {
                        undo();
                    }

                    throw;
                }

                return result;
            };

        // Loaded-vs-available skill tiers, one per conversation: keyed by the conversation's tool scope,
        // which the pool already carries across switches, and owned by it, so it is disposed with the
        // pool entry. The mode store is read directly because the pool's AgentProfile has no Tiers.
        var capabilityTiersByScope = new ConditionalWeakTable<ConversationToolScope, CapabilityTiers>();
        var chatModeStore = sp.GetRequiredService<IChatModeStore>();
        // Dev-only fault switches for the manual "PATCH fails" scenarios: in Development only,
        // SkillTiers:DevFailPatch=true fails every tier PATCH before a request is sent, and
        // SkillTiers:DevDelayPatchMs=N holds every tier PATCH N ms first (past the 10 s bounds = a timeout). Read
        // per call, so an edit to appsettings.Development.json takes effect live. Absent (the default) or any
        // other environment: no effect.
        var tierConfiguration = sp.GetRequiredService<IConfiguration>();
        var tierDevFaultsAllowed = sp.GetRequiredService<IHostEnvironment>().IsDevelopment();
        // A mode switch's own request, while the factory builds for it: where a tier setup that did not take is noted.
        var tierRequests = sp.GetRequiredService<IHttpContextAccessor>();

        var pool = new MultiTurnAgentPool(
            AttachingToMirror(context =>
            {
                var threadId = context.ThreadId;
                var mode = context.Mode;
                if (mode.Id == SystemChatModes.MiniWebAppBuilderModeId)
                {
                    if (
                        !sp.GetRequiredService<SandboxAppCatalog>().Enabled
                        || (
                            !sp.GetRequiredService<SandboxAppCatalog>().SameOriginDevelopment
                            && !sp.GetRequiredService<ConversationAuthorizer>().IsEnforced
                        )
                    )
                        throw new InvalidOperationException("Mini Web App Builder is unavailable on this host.");
                    mode = mode with
                    {
                        SystemPrompt =
                            mode.SystemPrompt + $" Workspace ID for Mini Web App links: {context.WorkspaceId}.",
                    };
                }
                // The capacity resolver rides on the lifecycle bundle so every loop built below — and every
                // sub-agent spawned from one — sizes its context against the model's window (#681). A bundle
                // minted here for the purpose publishes nothing and stores nothing, so the loop's lifecycle
                // behaviour is unchanged; it only gains the window.
                var lifecycleServices = capacityResolver is null
                    ? context.LifecycleServices
                    : (context.LifecycleServices ?? new MultiTurnLifecycleServices()) with
                    {
                        CapacityResolver = capacityResolver,
                    };
                // Anchor the model to the real current date. Injected once at the single mode entry
                // point so every derived system prompt (workspace suffix, medical context, etc.)
                // carries it. Without it, models fall back to a training-era date, distrust
                // correctly-dated web_search results as "future"/unreliable, and loop.
                mode = mode with
                {
                    SystemPrompt = SystemPromptAugmenter.PrependCurrentDate(mode.SystemPrompt, DateTimeOffset.UtcNow),
                };
                var providerId = context.ProviderId;
                var requestResponseDumpFileName = context.DumpFile;
                var workspaceId = context.WorkspaceId;
                // Per-caller sandbox identity (issue #153 M2). Null for the interactive UI — the
                // sandbox session and /mcp headers below fall back to the process default in that
                // case. Frozen for the pooled agent's lifetime; captured once here so every site in
                // this factory threads the same value.
                var callerCredential = context.CallerCredential;

                var isMedicalMode = mode.Id == SystemChatModes.MedicalKnowledgeModeId;
                var mcpBaseUrl = isMedicalMode ? llmQueryMcpBaseUrl : null;
                var normalizedProviderId = providerId.ToLowerInvariant();

                // What this mode is allowed to do, derived from its OWN tool selection rather than
                // from its id. The previous `mode.Id == WorkspaceAgentModeId` checks meant a COPY of
                // Workspace Agent - necessarily a different id - silently got no sandbox session, no
                // sandbox tools, no workflow launch tools and no collaboration surface. See
                // ModeCapabilities.
                //
                // A sandbox-backed mode resolves its session up front (sync-over-async, consistent
                // with the books wiring) and augments the system prompt with the workspace's absolute
                // host path - the local backend has no '/workspace' mount, so the model must use the
                // absolute path for the file tools. A mode with a PARTIAL sandbox allow-list (e.g.
                // Workflow Author's Read/Grep/Skill) gets the same session and a narrower tool slice
                // wired further below; this shared block establishes what they have in common.
                var caps = ModeCapabilities.Resolve(mode.EnabledCapabilityTools);
                if (caps.MiniAppDebugTools && !sp.GetRequiredService<SandboxAppCatalog>().Enabled)
                    throw new InvalidOperationException("Mini App debugging requires SandboxApps:Enabled.");
                if (caps.BrowserDebugTools)
                {
                    if (sp.GetRequiredService<BrowserDebugBindingStore>().UnavailableReason is { } browserReason)
                        throw new InvalidOperationException(browserReason);
                    if (callerCredential is not null)
                        throw new InvalidOperationException(
                            "Browser debugging currently requires an interactive conversation."
                        );
                    if (sandboxCredential.AppId != sp.GetRequiredService<BrowserDebugOptions>().GatewayAppId)
                        throw new InvalidOperationException(
                            "BrowserDebug:GatewayAppId must match this host's sandbox gateway app identity."
                        );
                }
                // True when the mode takes the whole gateway surface rather than a named subset.
                // Copilot uses its dynamic tool bridge for workspace functions. Host debug tools
                // need the image-aware MultiTurnAgent provider arm below.
                var hasFullSandboxSurface =
                    caps.SandboxTools
                    && caps.SandboxToolAllowList is null
                    && !caps.MiniAppDebugTools
                    && !caps.BrowserDebugTools;
                var sandboxRegistry = sp.GetRequiredService<SandboxSessionRegistry>();
                var sandboxLifetime = sp.GetRequiredService<SandboxGatewayLifetime>();
                // A sandbox release that moves this thread (POST sandbox/release) commits its new directory and
                // dedicated flag only after the old sandbox is gone. Wait for it before reading either, so an agent
                // admitted during the move builds in the new directory. This covers a shared thread becoming
                // dedicated too: it owns no sandbox yet, but the move is keyed by the thread. Sync-over-async like
                // the reads below: the pool's agent-factory delegate is synchronous (GetOrCreateAgent is sync).
                sandboxRegistry.WaitForOwnerMoveAsync(threadId).GetAwaiter().GetResult();
                var requestedWorkingDirectory = ConversationWorkingDirectory
                    .ReadAsync(sp.GetRequiredService<IConversationStore>(), threadId)
                    .GetAwaiter()
                    .GetResult();
                ConversationWorkingDirectory? conversationWorkingDirectory = null;
                if (requestedWorkingDirectory is not null)
                {
                    ConversationWorkingDirectory.EnsureSupported(providerId, caps.NeedsSandbox);
                }
                SandboxSession? sandboxSession = null;
                // The conversation's workspace tiers, read with the workspace below; they extend a tiered mode only.
                WorkspaceTiers? workspaceTiers = null;
                // Staged for the pool to publish as part of a successful agent-entry commit (WI #195): the
                // ONLY authoritative "this conversation has a sandbox workspace" signal for the file browser.
                SandboxEstablishedBinding? stagedBinding = null;
                var effectiveMode = mode;
                if (caps.NeedsSandbox)
                {
                    // Only the middleware providers (OpenAI/Anthropic/test/...) and - for a mode that
                    // takes the FULL gateway surface - Copilot are wired to route tool calls to the
                    // sandbox gateway. Reject the CLI-only providers and mock variants up front instead
                    // of creating an unused sandbox session and an agent with no sandbox tools.
                    //
                    // Keep the existing CLI mode restriction: host workflow/debug functions are
                    // registered only on the API provider arm. Plain workspace modes reach Copilot's
                    // filtered dynamic bridge, never an unfiltered external MCP endpoint.
                    var copilotCannotNarrowSandbox = !hasFullSandboxSurface && normalizedProviderId is "copilot";
                    if (
                        normalizedProviderId is "codex" or "claude" or "codex-mock" or "claude-mock" or "copilot-mock"
                        || copilotCannotNarrowSandbox
                    )
                    {
                        throw new ProviderUnavailableException(
                            normalizedProviderId,
                            $"Mode '{mode.Name}' supports the OpenAI/Anthropic"
                                + (hasFullSandboxSurface ? " and Copilot providers" : " providers")
                                + "; this provider is not wired for the sandbox"
                                + (
                                    copilotCannotNarrowSandbox
                                        ? " when the mode selects host workflow/debug functions or only some workspace tools."
                                        : "."
                                )
                        );
                    }

                    // Resolve the chosen workspace (null/empty → "default", identical to before)
                    // and mount its own directory. The store is resolved from the captured service
                    // provider; the context carries the workspace id the thread locked in.
                    var effectiveWorkspaceId = string.IsNullOrWhiteSpace(workspaceId)
                        ? SandboxSessionRegistry.DefaultWorkspaceId
                        : workspaceId;
                    var workspaceStore = sp.GetRequiredService<IWorkspaceStore>();
                    var workspace = workspaceStore.GetAsync(effectiveWorkspaceId).GetAwaiter().GetResult();
                    workspaceTiers = workspace?.Tiers;
                    var workspaceRef = BuildWorkspaceRef(effectiveWorkspaceId, workspace);
                    var envApplier = sp.GetRequiredService<SandboxEnvApplier>();
                    var effectiveEnv = envApplier
                        .ComputeEffectiveAsync(threadId, effectiveWorkspaceId, mode.Id, CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                    // Read on every build (restart, mode or provider switch, pool refresh), like the working
                    // directory. Fail-closed: an unreadable stored value throws rather than reading as false.
                    var readOnlyEgress = ConversationReadOnlyEgress
                        .ReadAsync(sp.GetRequiredService<IConversationStore>(), threadId)
                        .GetAwaiter()
                        .GetResult();
                    // First create carries the full merged map; a gateway-404 recreate only knows the
                    // workspace layer, which the Ensure call after the session resolves tops up.
                    workspaceRef = workspaceRef with
                    {
                        Env = effectiveEnv,
                        ReadOnlyEgress = readOnlyEgress,
                    };
                    // A dedicated sandbox is this thread's alone, and the gateway lets its agents write only in the
                    // conversation's working directory. Read on every build, fail-closed, like read-only egress.
                    if (
                        ConversationDedicatedSandbox
                            .ReadAsync(sp.GetRequiredService<IConversationStore>(), threadId)
                            .GetAwaiter()
                            .GetResult()
                    )
                    {
                        // Every way a dedicated thread gets an agent comes through here (provision, mode switch,
                        // fork, a mode edited after the fact), so this is the check nothing can route around.
                        if (ConversationDedicatedSandbox.ModeRefusal(caps) is { } modeRefusal)
                        {
                            throw new DedicatedSandboxModeUnsupportedException(modeRefusal);
                        }

                        workspaceRef = workspaceRef with
                        {
                            OwnerThreadId = threadId,
                            WorkingDir = ConversationDedicatedSandbox.ResolveWorkingDir(
                                requestedWorkingDirectory
                                    ?? throw new InvalidOperationException(
                                        $"Thread '{threadId}' has a dedicated sandbox but no working directory."
                                    ),
                                workspace?.WorkingDir
                            ),
                        };
                    }
                    if (workspace is not null)
                    {
                        try
                        {
                            sp.GetRequiredService<WorkspaceCatalogCompatibilityService>()
                                .ValidateForSessionAsync(workspace)
                                .GetAwaiter()
                                .GetResult();
                        }
                        catch (UnsupportedWorkspaceMarketplacesException ex)
                        {
                            throw new SandboxSessionUnavailableException(
                                effectiveWorkspaceId,
                                StatusCodes.Status400BadRequest,
                                ex.Message,
                                ex
                            );
                        }
                        catch (WorkspaceGatewayCatalogUnavailableException ex)
                        {
                            throw new SandboxSessionUnavailableException(
                                effectiveWorkspaceId,
                                StatusCodes.Status503ServiceUnavailable,
                                ex.Message,
                                ex
                            );
                        }
                    }

                    // Use the liveness-checked variant: the gateway evicts idle sessions on its own
                    // schedule, and reusing a cached-but-evicted handle silently strips the session's
                    // marketplace-provided tools (e.g. sandbox-Skill). This recreates the session on a
                    // gateway 404 so the agent always gets the full tool set without a process restart.
                    sandboxSession = sandboxRegistry
                        .GetOrCreateLiveSessionAsync(workspaceRef, credential: callerCredential)
                        .GetAwaiter()
                        .GetResult();
                    // The one place a thread is handed a sandbox (the pool refresh rebuilds through here when
                    // the session changes). A read-only thread must never run in a full-write sandbox, nor a
                    // normal thread in a read-only one.
                    if (
                        !string.Equals(
                            sandboxSession.OwnerThreadId,
                            workspaceRef.OwnerThreadId,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Thread '{threadId}' asked for the sandbox of owner '{workspaceRef.OwnerThreadId ?? "(shared)"}' "
                                + $"but got session '{sandboxSession.SessionId}' of owner '{sandboxSession.OwnerThreadId ?? "(shared)"}'."
                        );
                    }
                    if (sandboxSession.ReadOnlyEgress != workspaceRef.ReadOnlyEgress)
                    {
                        throw new InvalidOperationException(
                            $"Thread '{threadId}' asked for a sandbox with read-only egress = "
                                + $"{workspaceRef.ReadOnlyEgress} but got session '{sandboxSession.SessionId}' "
                                + $"with read-only egress = {sandboxSession.ReadOnlyEgress}."
                        );
                    }
                    loggerFactory
                        .CreateLogger("LmStreaming.Sample.SandboxBinding")
                        .LogInformation(
                            "Thread {ThreadId} bound to sandbox session {SessionId} (workspace {WorkspaceId}, "
                                + "app {AppId}, read-only egress {ReadOnlyEgress}, owner {OwnerThreadId}, "
                                + "working dir {WorkingDir})",
                            threadId,
                            sandboxSession.SessionId,
                            effectiveWorkspaceId,
                            (callerCredential ?? sandboxRegistry.DefaultCredential).AppId,
                            sandboxSession.ReadOnlyEgress,
                            sandboxSession.OwnerThreadId,
                            sandboxSession.WorkspaceWorkingDir
                        );
                    // The effective credential is the caller's or the process default (never null) — used for
                    // gateway calls. The THIRD arg preserves the original caller's provenance (null for the
                    // interactive UI) so the file-browser resolver can distinguish an interactive owner from
                    // an S2S caller even when the S2S caller reuses the default app id.
                    stagedBinding = new SandboxEstablishedBinding(
                        workspaceRef,
                        callerCredential ?? sandboxRegistry.DefaultCredential,
                        callerCredential,
                        sandboxSession.SessionId
                    );
                    // Register this agent's threadId against the session HERE — at the one boundary every
                    // sandbox-backed conversation passes through — rather than further down beside the
                    // subagent binding, which several provider branches (Copilot chief among them) return
                    // before ever reaching. Two things read this index and both are silently wrong when a
                    // thread is missing from it: the context-discovery webhook fans a context_file delivery
                    // out to the registered threads, and WorkspacePluginSelectionService.WaitForIdleAsync
                    // asks it which threads to check for an in-flight run — an unregistered thread reads as
                    // "idle", so a plugin-selection migration would tear down a session mid-turn.
                    // RegisterThread is idempotent, and mode-switch recreations preserve threadId by design
                    // (and don't fire the pool's ThreadRemoved event), so this registration survives them.
                    // A membership this build creates is its own: it is taken back if the build fails. One that
                    // was already there belongs to the live agent a refused switch leaves in place, and stays.
                    var routedSessionId = sandboxSession.SessionId;
                    if (!sandboxRegistry.GetThreads(routedSessionId).Contains(threadId, StringComparer.Ordinal))
                    {
                        failedBuildUndo.AddOrUpdate(
                            context,
                            () => sandboxRegistry.UnregisterThread(routedSessionId, threadId)
                        );
                    }

                    sandboxRegistry.RegisterThread(routedSessionId, threadId);
                    envApplier
                        .ApplyForThreadAsync(
                            threadId,
                            sandboxSession.SessionId,
                            effectiveWorkspaceId,
                            mode.Id,
                            CancellationToken.None
                        )
                        .GetAwaiter()
                        .GetResult();
                    // A dedicated sandbox needs no host-side cwd wrapper: the gateway already defaults its tools and
                    // shells to the working directory and enforces it. The wrapper would also be wrong there: it runs
                    // Bash through the operations API, which the gateway runs in the harness view, writable everywhere.
                    if (requestedWorkingDirectory is not null && sandboxSession.OwnerThreadId is null)
                    {
                        conversationWorkingDirectory = ConversationWorkingDirectory
                            .ResolveAsync(sandboxRegistry, sandboxSession, requestedWorkingDirectory)
                            .GetAwaiter()
                            .GetResult();
                    }
                    // The suffix must name the tools this agent ACTUALLY has, or the model will
                    // confidently claim tools (Write/Edit/Bash/...) that do not exist for it. Derived
                    // from the mode's own allow-list rather than from its id, so a narrowed copy gets a
                    // narrowed suffix instead of Workspace Agent's promises.
                    var wsSuffix = BuildWorkspaceSuffix(
                        sandboxSession.HostPath,
                        caps.SandboxTools ? caps.SandboxToolAllowList : new HashSet<string>(StringComparer.Ordinal)
                    );
                    if (requestedWorkingDirectory is not null)
                    {
                        wsSuffix += sandboxSession.OwnerThreadId is null
                            ? $"\nConversation shell/file default working directory: {requestedWorkingDirectory} (relative to workspace root). This is not a filesystem jail. Background Bash and unsupported sandbox tools are refused."
                            : $"\nConversation shell/file working directory: {requestedWorkingDirectory} (relative to workspace root). You can write only inside it; the rest of the workspace is read-only. Use /tmp for scratch files.";
                    }

                    // Seed any context files (CLAUDE.md / AGENTS.md) the gateway has already
                    // discovered into the system prompt. Mid-session deliveries land via the
                    // webhook + injector; this fills the boot-time hole where the gateway has
                    // already scanned the workspace before the first turn is sent.
                    var contextSuffix = TryBuildRootContextSuffix(
                        sandboxRegistry,
                        sandboxSession,
                        sp.GetRequiredService<ContextDiscoveryFormatter>(),
                        loggerFactory.CreateLogger("LmStreaming.Sample.ContextDiscoverySeed")
                    );
                    if (!string.IsNullOrEmpty(contextSuffix))
                    {
                        wsSuffix += contextSuffix;
                    }

                    effectiveMode = ApplyWorkspaceSuffix(mode, wsSuffix);
                }

                // *-mock providers reuse the same agent-loop helpers as their real counterparts;
                // the mock-host base URL is threaded into the SDK options as a per-spawn override
                // applied to the child CLI process's environment block.
                var mockBaseUrl = mockHostLifetime.BaseUrl;

                if (string.Equals(normalizedProviderId, "codex-mock", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(mockBaseUrl))
                    {
                        throw new ProviderUnavailableException(
                            "codex-mock",
                            "the in-process mock provider host is not running"
                        );
                    }

                    string codexEndpoint;
                    try
                    {
                        codexEndpoint = codexLifetime.EnsureStartedAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        throw new ProviderUnavailableException(
                            "codex-mock",
                            $"MCP server failed to start: {ex.Message}",
                            ex
                        );
                    }

                    return new MultiTurnAgentPool.AgentCreationResult(
                        CreateCodexAgentLoop(
                            threadId,
                            mode,
                            functionRegistry,
                            requestResponseDumpFileName,
                            conversationStore,
                            loggerFactory,
                            codexEndpoint,
                            mcpBaseUrl,
                            llmQueryMcpExamType,
                            mockBaseUrlOverride: $"{mockBaseUrl}/v1",
                            mockApiKeyOverride: "mock-token",
                            lifecycleServices: lifecycleServices
                        )
                    );
                }

                if (string.Equals(normalizedProviderId, "claude-mock", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(mockBaseUrl))
                    {
                        throw new ProviderUnavailableException(
                            "claude-mock",
                            "the in-process mock provider host is not running"
                        );
                    }

                    // Claude Agent SDK CLI appends /v1/messages itself, so the configured
                    // value must NOT end in /v1 (issue #29). Strip defensively so config drift
                    // doesn't silently turn into 404s.
                    var claudeMockBaseUrl = BaseUrlNormalizer.StripV1Suffix(mockBaseUrl);
                    return new MultiTurnAgentPool.AgentCreationResult(
                        CreateClaudeAgentLoop(
                            threadId,
                            mode,
                            requestResponseDumpFileName,
                            conversationStore,
                            loggerFactory,
                            mcpBaseUrl,
                            llmQueryMcpExamType,
                            mockBaseUrlOverride: claudeMockBaseUrl,
                            mockAuthTokenOverride: "mock-token",
                            lifecycleServices: lifecycleServices
                        )
                    );
                }

                if (string.Equals(normalizedProviderId, "copilot-mock", StringComparison.Ordinal))
                {
                    return string.IsNullOrWhiteSpace(mockBaseUrl)
                        ? throw new ProviderUnavailableException(
                            "copilot-mock",
                            "the in-process mock provider host is not running"
                        )
                        : new MultiTurnAgentPool.AgentCreationResult(
                            CreateCopilotAgentLoop(
                                threadId,
                                mode,
                                functionRegistry,
                                requestResponseDumpFileName,
                                conversationStore,
                                loggerFactory,
                                mockBaseUrlOverride: $"{mockBaseUrl}/v1",
                                mockApiKeyOverride: "mock-token",
                                lifecycleServices: lifecycleServices
                            )
                        );
                }

                if (string.Equals(normalizedProviderId, "codex", StringComparison.Ordinal))
                {
                    string codexEndpoint;
                    try
                    {
                        // Lazy MCP startup — fires on first codex agent creation regardless of
                        // boot mode. Sync-over-async is acceptable: this happens at most once
                        // per process from the pool's per-thread creation lock.
                        codexEndpoint = codexLifetime.EnsureStartedAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        throw new ProviderUnavailableException(
                            "codex",
                            $"MCP server failed to start: {ex.Message}",
                            ex
                        );
                    }

                    return new MultiTurnAgentPool.AgentCreationResult(
                        CreateCodexAgentLoop(
                            threadId,
                            mode,
                            functionRegistry,
                            requestResponseDumpFileName,
                            conversationStore,
                            loggerFactory,
                            codexEndpoint,
                            mcpBaseUrl,
                            llmQueryMcpExamType,
                            lifecycleServices: lifecycleServices
                        )
                    );
                }

                if (string.Equals(normalizedProviderId, "claude", StringComparison.Ordinal))
                {
                    return new MultiTurnAgentPool.AgentCreationResult(
                        CreateClaudeAgentLoop(
                            threadId,
                            mode,
                            requestResponseDumpFileName,
                            conversationStore,
                            loggerFactory,
                            mcpBaseUrl,
                            llmQueryMcpExamType,
                            lifecycleServices: lifecycleServices
                        )
                    );
                }

                if (string.Equals(normalizedProviderId, "copilot", StringComparison.Ordinal))
                {
                    var copilotResources = new List<IAsyncDisposable>();
                    // Keep hosted/Jina web tools conversation-local; the shared registry is a process
                    // singleton and must never retain an MCP client owned by one pooled agent.
                    var copilotRegistry = new FunctionRegistry();
                    var (copilotSharedContracts, copilotSharedHandlers) = functionRegistry.Build();
                    foreach (var contract in copilotSharedContracts)
                    {
                        if (copilotSharedHandlers.TryGetValue(contract.Name, out var handler))
                        {
                            _ = copilotRegistry.AddFunction(contract, handler, "SampleTools");
                        }
                    }

                    var cliHostedSearch = CopilotWebSearchRegistration.TryRegister(
                        copilotRegistry,
                        WebToolRegistrationPolicy.ResolveEnabledTools(mode.EnabledTools, mode.EnabledBuiltInTools),
                        s_copilotTokenProvider.Value,
                        s_copilotSession.Value,
                        new CopilotOptions(),
                        loggerFactory
                    );
                    if (cliHostedSearch.Resource is not null)
                        copilotResources.Add(cliHostedSearch.Resource);
                    try
                    {
                        _ = WebToolRegistrationPolicy.Apply(
                            copilotRegistry,
                            normalizedProviderId,
                            WebToolRegistrationPolicy.ResolveEnabledTools(mode.EnabledTools, mode.EnabledBuiltInTools),
                            jinaWebProvider,
                            webToolsOptions,
                            loggerFactory,
                            isCopilotBackedModel: true,
                            suppressWebSearch: cliHostedSearch.Registered
                        );

                        // Sandbox MCP header dict: X-Session-ID plus the app's sandbox auth headers.
                        // The caller's credential (S2S) wins over the process default so an S2S
                        // caller's /mcp tool calls carry its own identity; the interactive UI (null)
                        // falls back to the default (issue #153 M1/M2). Connect-time-frozen for the
                        // pooled agent by design — not re-evaluated per turn.
                        IReadOnlyList<string> sandboxToolNames = [];
                        if (hasFullSandboxSurface)
                        {
                            var sandboxMcpHeaders = new Dictionary<string, string>
                            {
                                ["X-Session-ID"] = sandboxSession!.SessionId,
                            };
                            AddSandboxAuthHeaders(sandboxMcpHeaders, callerCredential ?? sandboxCredential);
                            var sandboxTools = new FunctionRegistry();
                            var clients = ConnectFilteredHttpMcpClient(
                                sandboxTools,
                                "sandbox",
                                $"{sandboxLifetime.GatewayBaseUrl}/mcp",
                                sandboxMcpHeaders,
                                loggerFactory,
                                toolNames: null,
                                omitServerPrefix: true,
                                handlerDecorator: handler =>
                                    SandboxToolHealth.Wrap(
                                        SandboxBackgroundTaskTracker.Wrap(
                                            handler,
                                            sandboxRegistry,
                                            sandboxSession!.SessionId,
                                            threadId
                                        )
                                    ),
                                transportHandler: sp.GetKeyedService<HttpMessageHandler>(SandboxMcpTransportHandlerKey),
                                agentIdResolver: () => SandboxSubAgentIdentity.ForCurrentFlow(threadId),
                                // No tiers on this path, so a gateway search tool (which a gateway env default can
                                // list unasked) would be a new tool for the model, and SearchAgents finds nothing.
                                contractSink: (contract, _) => CapabilityTiers.IsGatewaySearchTool(contract.Name)
                            );
                            copilotResources.AddRange(clients.Cast<IAsyncDisposable>());
                            var (contracts, handlers) = sandboxTools.Build();
                            if (!contracts.Any())
                                throw new ProviderUnavailableException(
                                    normalizedProviderId,
                                    "Sandbox workspace tools are unavailable."
                                );
                            foreach (var contract in contracts)
                                _ = copilotRegistry.AddFunction(contract, handlers[contract.Name], "sandbox");
                            sandboxToolNames = [.. contracts.Select(contract => contract.Name)];
                        }

                        return new MultiTurnAgentPool.AgentCreationResult(
                            CreateCopilotAgentLoop(
                                threadId,
                                effectiveMode,
                                copilotRegistry,
                                requestResponseDumpFileName,
                                conversationStore,
                                loggerFactory,
                                workingDirectoryOverride: hasFullSandboxSurface ? sandboxSession!.HostPath : null,
                                lifecycleServices: lifecycleServices,
                                additionalEnabledTools: sandboxToolNames,
                                clientFactory: sp.GetKeyedService<
                                    Func<
                                        CopilotSdkOptions,
                                        Microsoft.Extensions.Logging.ILogger?,
                                        AchieveAi.LmDotnetTools.CopilotSdkProvider.Agents.ICopilotSdkClient
                                    >
                                >(CopilotSdkClientFactoryKey)
                            ),
                            copilotResources.Count == 0 ? null : copilotResources
                        );
                    }
                    catch
                    {
                        DisposeOwnedResources(copilotResources);

                        throw;
                    }
                }

                // ---- THE IN-PLACE SWITCH GATE ----
                //
                // Reaching here already proves the TARGET provider is on this (API/middleware) arm: the
                // six CLI-backed arms above each return from their own branch. So a switch that arrives
                // with a live MultiTurnAgentLoop is one this arm can serve BY RECONFIGURING that loop,
                // and a switch that crosses onto a CLI arm returned above without ever looking at
                // `Existing` — which is exactly the approved split (in place along this arm, today's
                // construct-before-evict recreate across arms). MultiTurnAgentLoop is the one
                // IReconfigurableAgent this host builds; the local is typed to the concrete loop because
                // every late-bound closure below is.
                var liveLoop = context.Existing?.Agent as MultiTurnAgentLoop;
                if (liveLoop is not null && context.Existing!.IsBusy)
                {
                    // Recreating instead would "succeed" by destroying the running turn and every child,
                    // armed wait and tool session the live loop owns — precisely what this branch exists
                    // to preserve. Refuse, and let the host answer 409. The pool has removed nothing at
                    // this point, so the thread is left exactly as it was.
                    throw new AgentBusyException(threadId);
                }

                // Instances this configuration TOOK OVER from the live one rather than building. They
                // belong to the conversation, not to this attempt, so the construction-failure path at
                // the bottom must leave them alone — the loop still serving the conversation is holding
                // them, and disposing them there would break a switch that was correctly refused.
                var carriedOver = new HashSet<object>(ReferenceEqualityComparer.Instance);

                // Built inside the try below and owned by this attempt until a loop takes it: the
                // construction-failure path disposes it, with any fallback agents it holds, unless
                // `providerAgentAdopted` says a loop already owns it.
                IStreamingAgent? providerAgent = null;
                var providerAgentAdopted = false;

                // Per-conversation tool registry: clone the shared (stateless) sample tools and
                // layer a FRESH TaskManager on top so every chat gets its own isolated todo list
                // (add-task / list-tasks / update-task / add-note / ...). Only the API-driven
                // middleware providers (OpenAI/Anthropic/test/test-anthropic) reach here — the CLI
                // providers (codex/claude/copilot and their *-mock variants) returned earlier and
                // ship their own task tracking, so they stay on the shared SampleTools-only registry.
                var conversationRegistry = new FunctionRegistry();
                var (sharedContracts, sharedHandlers) = functionRegistry.Build();
                foreach (var sharedContract in sharedContracts)
                {
                    if (sharedHandlers.TryGetValue(sharedContract.Name, out var sharedHandler))
                    {
                        _ = conversationRegistry.AddFunction(sharedContract, sharedHandler, "SampleTools");
                    }
                }
                // Held in a local, not constructed inline as an argument: the instance the tools close
                // over IS the conversation's board, and handed back on the AgentCreationResult below it
                // becomes the pool's read path (GET /todos). Constructed inline it was unreachable, and
                // the only way to see the board was to ask the agent to run list-tasks.
                //
                // Hydrated from the persisted projection when one exists (#590 review F-002): a pool
                // entry recreated after eviction, a provider/mode swap, or a restart must start from
                // the durable board, because a fresh empty manager's FIRST mutation would otherwise
                // persist a one-row board over it — the writer's empty-board guard no longer applies
                // once one row exists, and the projection's monotonic guard accepts it because the
                // fresh capture genuinely is newer. Sync-over-async matches the sandbox and books
                // wiring in this same factory.
                //
                // Held on the CONVERSATION's scope rather than rebuilt per configuration: an in-place
                // switch must hand the model the same board it was looking at a moment ago, and every
                // OnChanged subscriber wired further below (frame publisher, durable writer, nudges,
                // digests) would otherwise be added a second time by the second switch. The collaboration
                // handle is resolved here, with it, for the same reason — the loop keeps its own across a
                // reconfigure, so a second one minted for the new mode would be a directory nothing reads.
                var scope = ReusedResource<ConversationToolScope>(context.Existing, ConversationToolScope.ResourceKey);
                if (scope is null)
                {
                    var persistedBoard = ConversationTodoProjection
                        .LoadAsync(conversationStore, threadId)
                        .GetAwaiter()
                        .GetResult();
                    scope = new ConversationToolScope(loggerFactory.CreateLogger<ConversationToolScope>())
                    {
                        Board = persistedBoard is { IsEmpty: false }
                            ? TaskManager.FromSnapshot(persistedBoard)
                            : new TaskManager(),
                        Collaboration = CreateRootCollaboration(
                            collaborationHostOptions,
                            caps,
                            threadId,
                            mode.RootAgentName
                        ),
                    };
                }
                else
                {
                    _ = carriedOver.Add(scope);
                }

                if (!capabilityTiersByScope.TryGetValue(scope, out var capabilityTiers))
                {
                    capabilityTiers = scope.Own(
                        new CapabilityTiers(threadId, conversationStore, loggerFactory.CreateLogger<CapabilityTiers>())
                    );
                    capabilityTiersByScope.Add(scope, capabilityTiers);
                }

                var taskManager = scope.Board;
                _ = conversationRegistry.AddFunctionsFromObject(taskManager, providerName: "TaskManager");

                // Clone the per-conversation registry per-agent to avoid mutation, filtering by mode
                var filteredRegistry = BuildModeFilteredRegistry(conversationRegistry, mode.EnabledTools);

                // Add LlmQuery book search MCP tools — only for medical knowledge mode
                // Track MCP clients for proper disposal alongside the agent
                var ownedResources = new List<IAsyncDisposable>();
                // What this configuration wants OFFERED BACK to whoever configures this conversation
                // next, by stable key. Filled on a FRESH create too — that is what makes the FIRST
                // switch able to reuse anything at all — and holding an instance back from it is how a
                // resource is deliberately ended by the next switch.
                var reusableResources = new Dictionary<string, IAsyncDisposable>(StringComparer.Ordinal);
                // StartWorkflowAgent + friends: each launch spins up an ISOLATED controller loop with
                // its own model and restricted tool surface, wired further below once the conversation
                // loop exists (so an async workflow's completion notification can reach it). A
                // deployment can switch the whole LmWorkflow surface off without a redeploy via
                // WORKSPACE_AGENT_LMWORKFLOW_ENABLED=false. That switch now applies to EVERY mode that
                // asks for these tools, not only Workspace Agent, so "LmWorkflow off" means off
                // everywhere rather than off in one mode.
                // Read through configuration rather than the environment directly: the environment
                // provider sits inside it, so a deployment's variable applies exactly as before, and a
                // host test can flip the switch between two switches of one conversation without
                // touching process-global state.
                var lmWorkflowSwitchedOff = string.Equals(
                    sp.GetRequiredService<IConfiguration>()["WORKSPACE_AGENT_LMWORKFLOW_ENABLED"],
                    "false",
                    StringComparison.OrdinalIgnoreCase
                );
                var workspaceWorkflowEnabled = caps.StartWorkflowTools && !lmWorkflowSwitchedOff;
                // Deterministic mock-workflow testing: expose the workflow tool family for scripted providers
                // even in a mode that did not select it. Resolve this before the sub-agent catalog gate below,
                // because workflow delegates need that catalog's type routing and effort policy too. The
                // deployment kill switch still wins: "off" means off everywhere, scripted providers included.
                if (
                    !workspaceWorkflowEnabled
                    && !lmWorkflowSwitchedOff
                    && normalizedProviderId is "test" or "test-anthropic"
                )
                {
                    workspaceWorkflowEnabled = true;
                }

                // Kept alive without being registered. A conversation-owned resource a child spawned
                // earlier may still be calling through, so a configuration that does not select it
                // leaves it DORMANT — alive, hidden from the model, and there again on switching back —
                // rather than letting the pool dispose it under that child.
                void KeepDormant(string key, IAsyncDisposable resource)
                {
                    _ = carriedOver.Add(resource);
                    ownedResources.Add(resource);
                    reusableResources[key] = resource;
                }

                // Every live resource under a key prefix this configuration did not itself publish.
                void KeepDormantByPrefix(string keyPrefix)
                {
                    if (context.Existing is null)
                    {
                        return;
                    }

                    foreach (var (key, resource) in context.Existing.Resources)
                    {
                        if (key.StartsWith(keyPrefix, StringComparison.Ordinal) && !reusableResources.ContainsKey(key))
                        {
                            KeepDormant(key, resource);
                        }
                    }
                }
                if (!string.IsNullOrEmpty(mcpBaseUrl))
                {
                    // Keyed by what the connection is made of. A switch that keeps those reuses the SAME
                    // client, so a child spawned earlier keeps a working search handler rather than one
                    // over a disposed session; a changed exam type is a different connection and replaces it.
                    var booksClientKey =
                        $"{LlmQueryMcpClientResourceKeyPrefix}{mcpBaseUrl}|{llmQueryMcpExamType ?? "NeetPG"}";
                    var keptBooksClient = ReusedResource<McpClient>(context.Existing, booksClientKey);
                    var (_, mcpClients) = ConnectLlmQueryMcpClients(
                        filteredRegistry,
                        threadId,
                        mcpBaseUrl,
                        llmQueryMcpExamType,
                        loggerFactory,
                        existingClient: keptBooksClient
                    );
                    if (mcpClients.Count > 0)
                    {
                        if (keptBooksClient is not null && mcpClients.Contains(keptBooksClient))
                        {
                            _ = carriedOver.Add(keptBooksClient);
                        }

                        ownedResources.AddRange(mcpClients.Cast<IAsyncDisposable>());
                        reusableResources[booksClientKey] = mcpClients[0];
                    }
                }

                // Workflow authoring/mutation tools (SetWorkflow, GetWorkflow, SetCurrentNode,
                // SetState, SetNotes, AddNode, RemoveNode) run on THIS conversation loop, so the model
                // drives a workflow graph in place rather than handing it to an isolated controller.
                // Selected per mode; Workflow Author takes the whole family.
                if (caps.WorkflowAuthoringTools)
                {
                    // On the conversation's scope: this runtime IS the graph the model is editing, so a
                    // switch that rebuilt it would silently discard the workflow in progress. A later mode
                    // that does not select the authoring tools leaves it DORMANT — alive, hidden from the
                    // model, and there again on switching back — rather than ending it.
                    scope.AuthoringRuntime ??= WorkflowRuntime.CreateNew(
                        logger: loggerFactory.CreateLogger<WorkflowRuntime>()
                    );
                    // Narrowed to the names the mode selected, so the editor's per-tool checkboxes
                    // mean what they say; null allow-list (workflow:*) passes the family through.
                    _ = filteredRegistry.AddProvider(
                        ScopeWorkflowProvider(new WorkflowToolProvider(scope.AuthoringRuntime), caps)
                    );
                }

                if (caps.MiniAppDebugTools)
                {
                    var appCatalog = sp.GetRequiredService<SandboxAppCatalog>();
                    var appDebugProvider = new MiniAppDebugToolProvider(
                        sp.GetRequiredService<IWorkspaceFileBrowser>(),
                        sp.GetRequiredService<SandboxAppDiscovery>(),
                        sandboxSession!.SessionId,
                        string.IsNullOrWhiteSpace(workspaceId)
                            ? SandboxSessionRegistry.DefaultWorkspaceId
                            : workspaceId,
                        appCatalog.SameOriginDevelopment ? appCatalog.BrowserOrigin!.Host : appCatalog.AppDomain
                    );
                    _ = filteredRegistry.AddProvider(
                        AllowListedFunctionProvider.Wrap(appDebugProvider, caps.MiniAppDebugToolAllowList)
                    );
                }

                if (caps.BrowserDebugTools)
                {
                    var authorizer = sp.GetRequiredService<ConversationAuthorizer>();
                    var principal = authorizer.Current;
                    if (authorizer.IsEnforced && principal is null)
                        throw new InvalidOperationException(
                            "Browser debugging requires the current interactive principal."
                        );
                    var browserProvider = new BrowserDebugToolProvider(
                        sp.GetRequiredService<BrowserDebugBindingStore>(),
                        sp.GetRequiredService<BrowserDebugAccess>(),
                        sp.GetRequiredService<IWorkspaceFileBrowser>(),
                        sp.GetRequiredService<SandboxAppDiscovery>(),
                        new BrowserDebugGateway(
                            CreateBrowserGatewayClient(sandboxLifetime.GatewayBaseUrl, sandboxCredential)
                        ),
                        threadId,
                        workspaceId ?? SandboxSessionRegistry.DefaultWorkspaceId,
                        sandboxSession!.SessionId,
                        principal,
                        sp.GetRequiredService<SandboxAppCatalog>().Enabled,
                        loggerFactory.CreateLogger<BrowserDebugToolProvider>()
                    );
                    ownedResources.Add(browserProvider);
                    _ = filteredRegistry.AddProvider(
                        AllowListedFunctionProvider.Wrap(browserProvider, caps.BrowserDebugToolAllowList)
                    );
                }

                // Skill tiers run BEFORE the sandbox connect below: that connect's tools/list goes out with
                // the root's gateway agent id, so the Skill text it registers already lists only the root's
                // loaded + pinned skills. A mode without `tiers`, without sandbox tools or without Skill
                // leaves the instance inert: no gateway call, no agent id, no SearchSkill.
                var tierSessionId =
                    caps.SandboxTools
                    && sandboxSession is not null
                    && (caps.SandboxToolAllowList is null || caps.SandboxToolAllowList.Contains("Skill"))
                        ? sandboxSession.SessionId
                        : null;
                var modeTiers = tierSessionId is null
                    ? null
                    : chatModeStore.GetModeAsync(mode.Id).GetAwaiter().GetResult()?.Tiers;
                // The sandbox client this build connects below; a rotation lists Skill again through it.
                McpClient? tierSkillClient = null;
                // STAGED, not configured: the conversation's live tiers move only when this build becomes the
                // conversation's (the commits below). A refused switch or a throw disposes the stage unused, so the
                // live loop keeps its Skill, its selected skill search, agent id and view exactly as they were.
                using var tierStage = capabilityTiers
                    .StageAsync(
                        modeTiers is null ? null : ToTierSettings(modeTiers, workspaceTiers),
                        modeTiers is null
                            ? null
                            : new SkillTierGateway(
                                ct => sandboxRegistry.GetSkillCatalogAsync(tierSessionId!, agentId: null, ct),
                                async (agentId, set, ct) =>
                                {
                                    if (
                                        tierDevFaultsAllowed
                                        && tierConfiguration.GetValue<bool>("SkillTiers:DevFailPatch")
                                    )
                                    {
                                        throw new InvalidOperationException(
                                            "Dev fault switch SkillTiers:DevFailPatch is on; the tier PATCH was not sent."
                                        );
                                    }

                                    if (
                                        tierDevFaultsAllowed
                                        && tierConfiguration.GetValue<int>("SkillTiers:DevDelayPatchMs")
                                            is > 0
                                                and var delayMs
                                    )
                                    {
                                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                                    }

                                    // Keeps a denial another caller set on this agent: activation and every
                                    // rotation send a full reset, which alone would clear it.
                                    await sandboxRegistry
                                        .ReplaceSkillTiersKeepingDenialsAsync(tierSessionId!, agentId, set, ct)
                                        .ConfigureAwait(false);
                                },
                                ct => ListSandboxToolAsync(tierSkillClient, CapabilityTiers.SkillToolName, ct)
                            ),
                        CancellationToken.None
                    )
                    .GetAwaiter()
                    .GetResult();
                // A mode or provider switch answers with this (its Warning) once the build is the conversation's.
                if (tierStage.SetupWarning is { } tierWarning && tierRequests.HttpContext is { } tierRequest)
                {
                    tierRequest.Items[ConversationsController.TierSetupWarningItem] = tierWarning;
                }

                // This build's own sandbox listing presents the staged agent id; the live loop keeps the live one.
                using var tierBuildFlow = tierStage.EnterBuildFlow();
                if (tierStage.IsActive)
                {
                    _ = filteredRegistry.AddProvider(tierStage.RootProvider);
                }

                if (caps.SandboxTools)
                {
                    // Expose the sandbox file/shell tools via the gateway's MCP endpoint, bound to this
                    // agent's sandbox session by the X-Session-ID header and the app's sandbox auth
                    // headers. The caller's credential (S2S) wins over the process default so an S2S
                    // caller's /mcp calls carry its own identity; the interactive UI (null) falls back
                    // to the default (issue #153 M1/M2). Connect-time-frozen for the pooled agent; not
                    // re-evaluated per turn.
                    var sandboxMcpHeaders = new Dictionary<string, string>
                    {
                        ["X-Session-ID"] = sandboxSession!.SessionId,
                    };
                    AddSandboxAuthHeaders(sandboxMcpHeaders, callerCredential ?? sandboxCredential);

                    // Tools are exposed under their NATURAL names (Bash, Edit, ...): the `sandbox:`
                    // prefix a mode stores is a SELECTION id and never reaches the model. The gateway is
                    // the sole MCP server here, so no collisions. SandboxToolHealth.Wrap collapses the
                    // "container has no sandbox user" Docker-exec failure class into a single actionable
                    // message so the model stops retrying it.
                    //
                    // A null allow-list means the mode took the whole surface (sandbox:*) and must keep
                    // taking it, including tools a marketplace plugin adds later; a non-null one is an
                    // explicit subset and goes through the filtering connector.
                    //
                    // sandboxTransportHandler is the test seam (see SandboxMcpTransportHandlerKey): null
                    // in every production run (nothing registers this key), so both connectors fall
                    // through to their real-HttpClient path exactly as before the seam existed.
                    var sandboxTransportHandler = sp.GetKeyedService<HttpMessageHandler>(SandboxMcpTransportHandlerKey);
                    // The client is the session plus the identity it connects as; the allow-list is a
                    // SELECTION over the tools it serves, so a switch that only narrows or widens that
                    // selection reuses the same client and re-registers from it. A child spawned under the
                    // old mode keeps calling Bash/Read/Edit through a live session rather than a disposed one.
                    var sandboxClientKey = SandboxMcpClientResourceKey(
                        sandboxSession!.SessionId,
                        (callerCredential ?? sandboxCredential).AppId
                    );
                    var keptSandboxClient = ReusedResource<McpClient>(context.Existing, sandboxClientKey);
                    Func<FunctionContract, ToolHandler, ToolHandler>? cwdDecorator = conversationWorkingDirectory
                        is null
                        ? null
                        : (contract, handler) =>
                            conversationWorkingDirectory.Wrap(
                                contract,
                                handler,
                                sandboxRegistry,
                                sandboxSession.SessionId
                            );
                    // Every sandbox tool this build registers; the stage tiers them when the mode sets caps.tool.
                    var sandboxToolContracts = new List<FunctionContract>();
                    var sandboxClients = ConnectFilteredHttpMcpClient(
                        filteredRegistry,
                        "sandbox",
                        $"{sandboxLifetime.GatewayBaseUrl}/mcp",
                        sandboxMcpHeaders,
                        loggerFactory,
                        toolNames: CapabilityTiers.WithGatewaySearchTools(caps.SandboxToolAllowList),
                        omitServerPrefix: true,
                        // The tracker records which conversation started each background task, so its
                        // task_completed (which names no agent for a primary) reaches this conversation.
                        handlerDecorator: handler =>
                            SandboxToolHealth.Wrap(
                                SandboxBackgroundTaskTracker.Wrap(
                                    handler,
                                    sandboxRegistry,
                                    sandboxSession!.SessionId,
                                    threadId
                                )
                            ),
                        transportHandler: sandboxTransportHandler,
                        existingClient: keptSandboxClient,
                        namedHandlerDecorator: cwdDecorator,
                        // Per-agent gateway state (ADR 0040): a sub-agent calling these inherited tools sends
                        // its stable X-Sbx-Agent-ID (SandboxSubAgentIdentity); the primary sends none unless
                        // the mode has skill tiers, when it sends its thread id. No cleanup when a sub-agent
                        // stops (product decision) — a future "retire sub-agent" action is where
                        // SandboxClient.DeleteAgentAsync will be called. A client kept across a switch keeps
                        // the first build's closure; it reads the same per-conversation tiers instance.
                        agentIdResolver: () =>
                            SandboxSubAgentIdentity.ForCurrentFlow(threadId) ?? capabilityTiers.RootGatewayAgentId,
                        // Tiered: the root's Skill is served by the tiers instance, which swaps its text when
                        // a rotation changes what the root lists; every other tool registers as always and is
                        // reported to the stage. Untiered: registered as before. Either way the stage decides the
                        // gateway's search tools first, so an untiered mode and SearchAgents never reach a model.
                        contractSink: (contract, handler) =>
                        {
                            if (tierStage.TryDropGatewaySearchTool(contract.Name))
                            {
                                return true;
                            }

                            if (!tierStage.IsActive)
                            {
                                return false;
                            }

                            if (tierStage.TryAttachRootSkill(contract, handler))
                            {
                                return true;
                            }

                            sandboxToolContracts.Add(contract);
                            return false;
                        },
                        // A gateway that lists no tools is not ready (e.g. 503 session_sources_warming while a
                        // reloaded session restores its skills). The tool list is frozen at build and sub-agents
                        // inherit it, so refuse the build with a retryable 503 rather than pool a tool-less agent.
                        emptyListing: () =>
                            new SandboxSessionUnavailableException(
                                sandboxSession!.WorkspaceId,
                                StatusCodes.Status503ServiceUnavailable,
                                $"Sandbox session '{sandboxSession.SessionId}' listed no tools; its tools are not "
                                    + "ready yet. Retry shortly."
                            )
                    );

                    if (sandboxClients.Count > 0)
                    {
                        tierSkillClient = sandboxClients[0];
                        // SC7: the HTTP MCP servers the sandbox's plugins declare join the tiered tools, reachable only
                        // through ExecuteTool, so only a build that offers it fetches and connects. Their credentials
                        // come only from the egress key for each server's host; see RemoteMcpServerPlan.
                        if (tierStage.OffersExecuteTool)
                        {
                            var remoteSessionId = sandboxSession!.SessionId;
                            var remoteMcp = RemoteMcpConnector
                                .ConnectAsync(
                                    ct => sandboxRegistry.GetMcpServersAsync(remoteSessionId, ct),
                                    sp.GetRequiredService<PredefinedKeyRegistry>(),
                                    tierConfiguration.GetValue<bool>("RemoteMcp:AllowLoopbackHttp"),
                                    sp.GetKeyedService<HttpMessageHandler>(RemoteMcpTransportHandlerKey),
                                    loggerFactory.CreateLogger(typeof(RemoteMcpConnector).FullName!),
                                    remoteSessionId,
                                    CancellationToken.None,
                                    tierConfiguration.GetSection("RemoteMcp:AllowedOrigins").Get<string[]>() ?? []
                                )
                                .GetAwaiter()
                                .GetResult();
                            foreach (var remoteTool in remoteMcp.Tools)
                            {
                                _ = filteredRegistry.AddFunction(
                                    remoteTool.Contract,
                                    remoteTool.Handler,
                                    RemoteMcpConnector.ProviderName
                                );
                                sandboxToolContracts.Add(remoteTool.Contract);
                            }

                            ownedResources.AddRange(remoteMcp.Resources);
                        }

                        // Only a connect that listed tools reports them: a failed sandbox connect leaves the tool view as
                        // it was. A failed remote MCP fetch or connect does not: it returns no tools, as a success would,
                        // so those tools are left out of this build's catalog. On a first build that seeds the tool
                        // kind, the persisted seed then omits a remote tool the mode's loaded list names; it stays
                        // available, not loaded, until a rotation records a use. Pins are re-resolved every build.
                        tierStage.AttachTools(sandboxToolContracts);
                        if (keptSandboxClient is not null && sandboxClients.Contains(keptSandboxClient))
                        {
                            _ = carriedOver.Add(keptSandboxClient);
                        }

                        ownedResources.AddRange(sandboxClients.Cast<IAsyncDisposable>());
                        reusableResources[sandboxClientKey] = sandboxClients[0];
                    }
                    else
                    {
                        // The sandbox MCP endpoint is unreachable. Booting anyway is intentional
                        // (best-effort demo), but the workspace suffix added above claims tools this
                        // agent does not have - rebuild the prompt from the original mode with an
                        // honest degraded-mode notice instead, so the model tells the user rather than
                        // hallucinating tool calls.
                        effectiveMode = mode with
                        {
                            SystemPrompt =
                                mode.SystemPrompt
                                + "\n\nIMPORTANT: The sandbox workspace is currently UNAVAILABLE (its MCP endpoint "
                                + "could not be reached), so NO file or shell tools exist in this conversation. "
                                + "Do not claim or attempt to use them. Tell the user the workspace is offline and "
                                + "that restarting the app (or the sandbox gateway) should restore it.",
                        };
                        loggerFactory
                            .CreateLogger<Program>()
                            .LogWarning(
                                "Mode {ModeName} is running WITHOUT sandbox tools for thread {ThreadId}; "
                                    + "the system prompt now reports degraded mode instead of claiming tools",
                                mode.Name,
                                threadId
                            );
                    }
                }

                // A sandbox client this configuration did not take over — the mode has no sandbox, or
                // the session or identity changed — stays dormant for the children still holding it.
                KeepDormantByPrefix(SandboxMcpClientResourceKeyPrefix);

                // WebFetch/WebSearch fallback tools for providers without a native web capability.
                // Applied AFTER the MCP additions so collision detection sees the final per-conversation
                // tool set. Gated by the provider allow-list and the mode's EnabledTools (function-tool
                // list); the native built-in path (modeBuiltInAllowList, below) is governed separately
                // and left untouched.
                // Resolve the discovered Copilot model (if any) backing this provider once; it drives
                // the reasoning and web-tool wiring below. ResolveModelIdForProvider sets the model id.
                var isCopilotBackedModel = providerRegistry.TryGetCopilotModel(
                    normalizedProviderId,
                    out var copilotModelInfo
                );
                // Same resolution for a discovered Anthropic-compatible provider-family model (e.g.
                // DeepSeek); whether there is one drives the web-tool wiring below.
                var isAnthropicCompatModel = providerRegistry.TryGetAnthropicCompatModel(normalizedProviderId, out _);

                var enabledWebTools = WebToolRegistrationPolicy.ResolveEnabledTools(
                    mode.EnabledTools,
                    mode.EnabledBuiltInTools
                );
                // One hosted-search session per conversation: the same MCP client serves every Copilot
                // model, so a switch between them re-registers from the client it already has.
                var keptHostedSearch = ReusedResource<IAsyncDisposable>(context.Existing, HostedSearchResourceKey);
                var hostedSearch = isCopilotBackedModel
                    ? CopilotWebSearchRegistration.TryRegister(
                        filteredRegistry,
                        enabledWebTools,
                        s_copilotTokenProvider.Value,
                        s_copilotSession.Value,
                        new CopilotOptions(),
                        loggerFactory,
                        existingResource: keptHostedSearch
                    )
                    : new CopilotWebSearchRegistrationResult(false, null, string.Empty);
                if (hostedSearch.Resource is not null)
                {
                    if (ReferenceEquals(hostedSearch.Resource, keptHostedSearch))
                    {
                        _ = carriedOver.Add(keptHostedSearch);
                    }

                    ownedResources.Add(hostedSearch.Resource);
                    reusableResources[HostedSearchResourceKey] = hostedSearch.Resource;
                }
                else if (keptHostedSearch is not null)
                {
                    KeepDormant(HostedSearchResourceKey, keptHostedSearch);
                }

                try
                {
                    var webToolStatuses = WebToolRegistrationPolicy.Apply(
                        filteredRegistry,
                        normalizedProviderId,
                        enabledWebTools,
                        jinaWebProvider,
                        webToolsOptions,
                        loggerFactory,
                        isCopilotBackedModel,
                        isAnthropicCompatModel,
                        suppressWebSearch: hostedSearch.Registered
                    );
                    if (webToolStatuses.Count > 0)
                    {
                        var webToolsLogger = loggerFactory.CreateLogger<Program>();
                        foreach (var status in webToolStatuses)
                        {
                            webToolsLogger.LogInformation("WebTools: {Status}", status);
                        }
                    }

                    var modelId = ResolveModelIdForProvider(providerRegistry, normalizedProviderId);

                    // Built-in (server-side) tools are selected by the MODE — never injected per
                    // provider or via a per-mode override. A mode declares its server-side built-ins in
                    // EnabledBuiltInTools (e.g. Workspace Agent => ["web_search"], decoupled from its
                    // empty function-tool allow-list); when that is null we fall back to EnabledTools for
                    // backward compat (e.g. Research Assistant lists web_search there). A mode that
                    // enables nothing gets no built-ins. This keeps tool availability mode-driven and
                    // leaves each provider's core behavior unchanged — we never add a tool the active
                    // mode didn't ask for.
                    var allBuiltInTools = GetBuiltInToolsForProvider(normalizedProviderId);
                    var modeBuiltInAllowList = mode.EnabledBuiltInTools ?? mode.EnabledTools;
                    var filteredBuiltInTools = ModeToolFilter.FilterBuiltInTools(allBuiltInTools, modeBuiltInAllowList);
                    var fallbackWebTools = new FallbackWebTools(
                        filteredRegistry,
                        enabledWebTools,
                        jinaWebProvider,
                        webToolsOptions,
                        loggerFactory,
                        hostedSearch.Registered
                    );
                    providerAgent = WithConfiguredModelFallback(
                        sp,
                        normalizedProviderId,
                        agentFactory(normalizedProviderId),
                        agentFactory,
                        modeBuiltInAllowList,
                        fallbackWebTools
                    );

                    // Surface model reasoning (provider→Thinking/Reasoning mapping). A provisioned root
                    // effort is read from durable conversation metadata here, at the request-options build
                    // boundary, so it survives pool eviction and host restart. Null preserves the pre-existing
                    // provider default shape; empty explicitly omits effort; non-empty values are capability-
                    // shaped for the discovered model.
                    var requestedRootEffort = ConversationRootReasoningEffort
                        .ReadAsync(conversationStore, threadId)
                        .GetAwaiter()
                        .GetResult();
                    var rootReasoningLogger = loggerFactory.CreateLogger("LmStreaming.Sample.RootReasoning");
                    var extraProperties = BuildConversationReasoningExtraProperties(
                        providerRegistry,
                        isCopilotBackedModel ? copilotModelInfo.Id : normalizedProviderId,
                        normalizedProviderId,
                        requestedRootEffort,
                        onUnsupportedEffort: effort =>
                            rootReasoningLogger.LogWarning(
                                "Root reasoning effort {RequestedReasoningEffort} cannot be capability-shaped for "
                                    + "provider {ProviderId}; preserving the provider's default reasoning shape",
                                effort,
                                normalizedProviderId
                            )
                    );
                    rootReasoningLogger.LogInformation(
                        "Root reasoning configuration for thread {ThreadId}: requested effort "
                            + "{RequestedReasoningEffort}, shaped effort {ShapedReasoningEffort}",
                        threadId,
                        requestedRootEffort,
                        ReadShapedReasoningEffort(extraProperties)
                    );

                    // Sub-agent orchestration options. Only the middleware providers reach this
                    // path — the CLI providers (codex/claude/copilot and their *-mock variants)
                    // returned earlier and have no sub-agent hook, so they are out of scope. Mock
                    // providers (test/test-anthropic) go through the ITestAgentBuilder DI seam for
                    // their base catalog (scripted templates for E2E); real providers start from the
                    // shared built-ins. BOTH then get the same workspace + marketplace enrichment when
                    // a sandbox session is active, so the Agent tool advertises an identical catalog
                    // regardless of provider — and the mock-only instruction-chain tool_schema probe
                    // can validate the workspace-discovered/marketplace sub-agents. In all cases the
                    // Legacy AgentFactory still builds a fresh parent-backend agent. The
                    // characteristics-aware factory below can instead route a resolved Copilot model
                    // through its own transport, and safely falls back to the parent provider agent.
                    var isTestMode =
                        string.Equals(normalizedProviderId, "test", StringComparison.Ordinal)
                        || string.Equals(normalizedProviderId, "test-anthropic", StringComparison.Ordinal);
                    // Sync-over-async on the agent-creation factory delegate: there is no async
                    // seam exposed by the pool's agent factory contract, and this runs on the
                    // pool-creation path (no ASP.NET SynchronizationContext) so a .Result here
                    // cannot deadlock. The blocking call is HTTP only when a sandbox session is
                    // active; otherwise it completes synchronously.
                    IStreamingAgent subAgentFactory() => agentFactory(normalizedProviderId);

                    // Root collaboration for THIS conversation (#244), or null when it resolved to off
                    // for the chat mode the conversation was created under. Every descendant (ordinary
                    // sub-agent, workflow controller, workflow delegate) receives THIS handle by
                    // reference, so there is exactly one directory and one ledger per conversation — and
                    // that is why it is resolved once on the scope rather than per mode: the loop keeps
                    // its own handle across a reconfigure, so a switch cannot turn collaboration on or
                    // off for an existing conversation without splitting the directory in two.
                    var rootCollaboration = scope.Collaboration;

                    var characteristicsAgentFactory = new CharacteristicsAgentFactory(
                        providerRegistry,
                        providerAgent,
                        model =>
                            sp.GetRequiredService<CopilotModelAgentFactory>()(
                                model,
                                loggerFactory,
                                sp.GetRequiredService<RetryOptions>(),
                                ReasoningReplaySettings.IsOn(sp.GetRequiredService<IConfiguration>(), model.Id)
                            ),
                        loggerFactory.CreateLogger<CharacteristicsAgentFactory>(),
                        parentCopilotModel: isCopilotBackedModel ? copilotModelInfo : null,
                        // Parent-model-reuse fallback: a classic Copilot Anthropic parent (advertises no
                        // efforts, so Copilot shaping is empty) or a non-Copilot parent still passes its OWN
                        // reasoning (e.g. a classic Thinking budget) to an inherited-model sub-agent.
                        parentReasoningExtraProperties: extraProperties
                    ).Create;
                    var outputTokenPolicy = sp.GetRequiredService<AgentOutputTokenPolicy>();
                    // Gated on the mode's own selection: a mode that records an explicit capability
                    // list with no subagents: entry gets NO delegation tools. A legacy mode (null
                    // list) resolves to ModeCapabilities.LegacyDefaults, whose SubAgents is true, so
                    // every mode that predates capability selection keeps the Agent tool it has
                    // always had.
                    // Workflow controllers spawn delegates through the same catalog and mode policy even when
                    // the root mode deliberately hides the ordinary Agent tool family. Build the options for
                    // either consumer; ApplySubAgentToolNarrowing below still keeps the root surface closed when
                    // caps.SubAgents is false.
                    // A headless conversation (ProvisionConversationRequest.DisableClientTools) has no client
                    // to answer a question or show a notification, so the whole tree loses both client tools;
                    // the host-wide ClientTools:AskUserQuestion switch still applies on top.
                    var clientToolsDisabled = ConversationClientTools
                        .ReadDisabledAsync(sp.GetRequiredService<IConversationStore>(), threadId)
                        .GetAwaiter()
                        .GetResult();
                    var questionToolEnabled = askUserQuestionToolEnabled && !clientToolsDisabled;
                    var notifyClientToolEnabled = !clientToolsDisabled;
                    var subAgentOptions =
                        !caps.SubAgents && !workspaceWorkflowEnabled
                            ? null
                            : BuildSubAgentOptionsAsync(
                                    isTestMode,
                                    sp.GetRequiredService<ITestAgentBuilder>(),
                                    loggerFactory,
                                    subAgentFactory,
                                    characteristicsAgentFactory,
                                    sandboxSession,
                                    sp.GetRequiredService<WorkspaceSubAgentLoader>(),
                                    sp.GetRequiredService<MarketplaceSubAgentLoader>(),
                                    sp.GetRequiredService<IWorkspaceStore>(),
                                    loggerFactory.CreateLogger("LmStreaming.Sample.SubAgentCatalog"),
                                    // The profile carries the mode's sub-agent prompt fragment (#610);
                                    // `mode` and `effectiveMode` hold identical fragment fields (the
                                    // `with` clauses above only rewrite SystemPrompt), so pass the
                                    // unaugmented profile.
                                    mode,
                                    includeAskUserQuestionTool: questionToolEnabled,
                                    includeNotifyClientTool: notifyClientToolEnabled
                                )
                                .GetAwaiter()
                                .GetResult();

                    if (subAgentOptions is not null)
                    {
                        subAgentOptions = outputTokenPolicy.ApplyDelegated(subAgentOptions);
                    }

                    // Applied here, before the workflow/transcript blocks below add their own `with`
                    // clauses, so the narrowing cannot be lost to a later record copy.
                    subAgentOptions = ApplySubAgentToolNarrowing(subAgentOptions, caps);
                    subAgentOptions = fallbackWebTools.WithoutHiddenTools(subAgentOptions);

                    // #623 warning floor — wired UNCONDITIONALLY (not gated on the mode's
                    // SubAgentRequiredTools opt-in): when a spawn's dispatch prompt orders board work,
                    // or this conversation's board has a task assigned to the spawn's name, and the
                    // resolved toolset carries no task tools, the manager logs a Warning naming the
                    // template instead of letting the mismatch stay silent.
                    if (subAgentOptions is not null)
                    {
                        subAgentOptions = subAgentOptions with
                        {
                            TaskToolNames = ModeSubAgentRequiredTools.TaskToolNames,
                            TaskAssignmentProbe = name => HasOpenTaskAssignedTo(taskManager, name),
                        };
                    }

                    // Skill tiers per sub-agent: a spawning child that inherits Skill/SearchSkill gets its own
                    // (its own view, gateway id and Skill text). This conversation's tiers instance answers null
                    // while inert, so an untiered child inherits exactly as before. A template whose tools list
                    // names Skill also gets a skill search (the gateway's SearchSkills, else SearchSkill): its Skill
                    // lists only the Loaded skills, and the search finds the rest. An untiered parent has neither,
                    // so nothing is added there.
                    // Sub-agent tiers: the root's Agent tool lists the templates the tiers name (null while
                    // untiered: every template, as before). The root's agent and plugin searches are never
                    // inherited; SearchTool and ExecuteTool are, and each child gets its own over its own view. A
                    // template whose tools name ExecuteTool also gets SearchTool: ExecuteTool runs the child's
                    // available tools and SearchTool finds them. An untiered parent has neither.
                    if (subAgentOptions is not null)
                    {
                        subAgentOptions = subAgentOptions with
                        {
                            InheritedToolOverride = capabilityTiers.ForInheritedToolAsync,
                            CompanionToolNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                            {
                                // Only one of the two skill searches exists in a session; the parent cannot grant the other.
                                [CapabilityTiers.SkillToolName] =
                                [
                                    CapabilityTiers.SearchSkillToolName,
                                    CapabilityTiers.GatewaySearchSkillsToolName,
                                ],
                                [CapabilityTiers.ExecuteToolToolName] = [CapabilityTiers.SearchToolToolName],
                            },
                            ListedTemplates = capabilityTiers.ListedTemplates,
                            NonInheritedToolNames =
                            [
                                .. subAgentOptions.NonInheritedToolNames ?? [],
                                CapabilityTiers.SearchAgentToolName,
                                CapabilityTiers.SearchPluginToolName,
                            ],
                        };
                    }

                    // Route a spawn's modelIntelligence tier (the Agent tool's argument, or a workflow task's
                    // tier) to a concrete model via the host's tier ladder, climbing to the nearest higher
                    // configured tier when the requested one is unmapped. The library stays catalog-agnostic;
                    // the ladder lives in the sample. These conversation sub-agents take the CHARACTERISTICS
                    // path, which builds a transport-correct provider for the resolved model itself, so no
                    // TierAgentFactory is needed here (unlike the controller's plain-path delegates below).
                    if (subAgentOptions is not null)
                    {
                        var subAgentModelResolver = sp.GetRequiredService<SubAgentModelResolver>();
                        // The conversation's own default sub-agent model, set by the headless caller at
                        // provision (ProvisionConversationRequest.SubAgentModelId). This is what lets a
                        // caller run a cheap orchestrator and stronger workers; without it the caller can
                        // only choose the conversation's provider id, which every child then inherits.
                        // Read here, at the point of use, so the value cannot be accepted at provision and
                        // then quietly drive nothing — the state #529 found it in.
                        var conversationSubAgentModelId = ConversationSubAgentModel
                            .ReadAsync(sp.GetRequiredService<IConversationStore>(), threadId)
                            .GetAwaiter()
                            .GetResult();
                        subAgentOptions = subAgentOptions with
                        {
                            TierModelResolver = tier => subAgentModelResolver.ResolveClimbing(null, tier),
                            // Guard the Agent tool's free-form `model` override: validate it against the
                            // discovered Copilot catalog (drop unknown ids → inherit parent instead of a
                            // provider BadRequest) and surface the valid ids in the tool descriptor so the
                            // LLM picks a real one in the first place.
                            ModelOverrideValidator = subAgentModelResolver.IsKnownModel,
                            AvailableModelIds = subAgentModelResolver.AvailableModelIds,
                            DefaultSubAgentModelId = conversationSubAgentModelId,
                        };
                    }

                    // Ordinary conversation sub-agents (characteristics path) inherit the parent's thinking as
                    // an effort FLOOR (Option A: High) — applied only when the parent can itself think, so an
                    // inherited-model sub-agent reasons like the launching conversation instead of running
                    // un-nudged. A template that lowers its own Effort, pins a model, or tier-resolves one
                    // overrides the floor (SubAgentManager). The parent "can think" when it has reasoning
                    // metadata OR is an adaptive Copilot model — an adaptive model reasons on its own via
                    // output_config.effort, and a conversation that explicitly opts out of an effort request
                    // can still carry no metadata for it. Workflow plain-path delegates use the controller's
                    // characteristics factory, which shapes the final selected model separately.
                    var parentCanThink =
                        !extraProperties.IsEmpty || (isCopilotBackedModel && copilotModelInfo.SupportsAdaptiveThinking);
                    if (subAgentOptions is not null && parentCanThink)
                    {
                        subAgentOptions = subAgentOptions with { InheritedEffort = ReasoningEffort.High };
                    }

                    // When a sandbox session is active, share the catalog with the session
                    // registry so the context-discovery webhook can activate newly discovered
                    // subagents into the same source the loop is reading. Without a session there
                    // is no webhook path, so the loop falls back to wrapping the static templates
                    // in a private source inside its ctor.
                    // Skipped on an in-place switch: the loop KEEPS its template source across a
                    // reconfigure, so a fresh one built here could never be adopted — and re-binding
                    // would leave the session registry handing the context-discovery webhook a source
                    // the loop no longer reads, which is a silently one-sided catalog.
                    MutableSubAgentTemplateSource? sharedSubAgentSource = null;
                    if (liveLoop is null && sandboxSession is not null && subAgentOptions is not null)
                    {
                        var binding = BindConversationSubAgents(
                            sp.GetRequiredService<SandboxSessionRegistry>(),
                            sandboxSession.SessionId,
                            threadId,
                            subAgentOptions.Templates,
                            subAgentFactory,
                            characteristicsAgentFactory
                        );
                        sharedSubAgentSource = binding.Source;
                        // The tiers index and list this conversation's templates from the same source, so a
                        // discovered sub-agent is searchable as soon as it registers. Before the commit below.
                        capabilityTiers.AttachAgents(binding.Source);
                    }

                    // Declared before construction so the trigger-options closure below can read the
                    // just-built loop's SubAgentManager: the loop consumes AdditionalRegistrations
                    // inside its own ctor, so a subagent-kind source can't be handed the manager
                    // directly — it resolves it lazily once the loop (and thus the manager) exists.
                    //
                    // On an in-place switch this is ALREADY the conversation's live loop, assigned here
                    // rather than below so the late-bound closures built between this point and the loop
                    // construction — the trigger sources' SubAgentManager accessor, the workflow
                    // completion notifier, the root usage sink, the inherited tool snapshot — resolve to
                    // the real loop on both branches instead of staying null forever on this one.
                    MultiTurnAgentLoop agent = liveLoop!;
                    // #145: attach the durable notify-wait store + this thread's id so notify-mode waits
                    // survive a process restart (TriggerRuntime restores/reconciles them on thread
                    // recovery). Set via a record `with` on Build's result so SampleTriggerRegistrations.Build
                    // keeps its trigger-source-only responsibility. Test-mode/mock-provider ONLY today — same
                    // gate as the triggerOptions pass-through at the loop ctor below; real-provider rollout is
                    // tracked in #161. (When !isTestMode the whole triggerOptions object is discarded there,
                    // so leaving the store null keeps it from being attached to a thrown-away options value.)
                    var triggerOptions = SampleTriggerRegistrations.Build(
                        sandboxEnabled: sandboxSession is not null,
                        subAgentManagerAccessor: () => agent?.SubAgentManager,
                        loggerFactory: loggerFactory,
                        // #142: the real Bash-tool exit bridge. Scoped to THIS conversation's sandbox
                        // session via the registry's credentialed file surface; the observer polls the
                        // wait-file convention (.lm-waits/<handle>/{exit,out}) and never runs commands
                        // itself — execution policy stays in the Bash tool.
                        processExitObserver: sandboxSession is not null
                            ? new SandboxProcessExitObserver(
                                new WorkspaceWaitFileReader(sandboxRegistry, sandboxSession.SessionId),
                                TimeProvider.System,
                                logger: loggerFactory.CreateLogger<SandboxProcessExitObserver>()
                            )
                            : null
                    ) with
                    {
                        NotifyWaitStore = isTestMode ? notifyWaitStore : null,
                        ThreadId = isTestMode ? threadId : null,
                    };

                    // Wire the StartWorkflowAgent tool family onto the conversation registry (Workspace Agent
                    // mode). Declared before the loop ctor so the launch tools are registered before the
                    // sub-agent snapshot is taken; the completion notifier is late-bound to `agent` (assigned
                    // just below). This replaces #130's direct SetWorkflow/GetWorkflow wiring.
                    // Looked up BEFORE the mode gate. The manager owns the running workflow runs and their
                    // controller loops, so a mode that does not select the launch tools leaves it dormant
                    // (the else branch below) rather than ending every run in flight.
                    var keptWorkflowManager = ReusedResource<WorkflowManager>(
                        context.Existing,
                        WorkflowManagerResourceKey
                    );
                    if (keptWorkflowManager is not null)
                    {
                        _ = carriedOver.Add(keptWorkflowManager);
                    }

                    if (workspaceWorkflowEnabled)
                    {
                        // Q2: the controller runs on a single, FIXED, pre-configured model — a configured
                        // value if present, else the conversation's own default model. Never the caller's.
                        var configuredControllerModel = Environment.GetEnvironmentVariable("WORKFLOW_CONTROLLER_MODEL");
                        var controllerModelId = string.IsNullOrWhiteSpace(configuredControllerModel)
                            ? modelId
                            : configuredControllerModel;

                        // Q5: concurrent-workflow cap defaults to 8, overridable via config.
                        var maxConcurrentWorkflows =
                            int.TryParse(
                                Environment.GetEnvironmentVariable("WORKFLOW_MAX_CONCURRENT"),
                                out var configuredCap
                            )
                            && configuredCap >= 1
                                ? configuredCap
                                : 8;

                        // Build the controller delegate options for a given provider — so a StartWorkflowAgent
                        // run with a preferred provider spawns its delegates on THAT provider (agent factory
                        // bound to it). The fixed default below uses the conversation's provider.
                        SubAgentOptions BuildControllerOptions(string providerId)
                        {
                            // Share the launching conversation's ENRICHED catalog (built-ins + workspace-discovered
                            // + marketplace) with the controller so a workflow delegate can spawn the SAME
                            // subagent_types the primary agent and its sub-agents can — not just general-purpose/
                            // researcher (the bug: a delegate asking for a plugin type got "Unknown template …
                            // Available: general-purpose, researcher"). Prefer the LIVE shared source so mid-session
                            // context-discovery registrations flow into the controller too; fall back to the static
                            // enriched snapshot; both are supersets of the built-ins. With neither (no sandbox AND
                            // no sub-agent options) fall back to the built-ins-only catalog.
                            var enrichedCatalog = sharedSubAgentSource?.Templates ?? subAgentOptions?.Templates;
                            var controllerTemplates = enrichedCatalog is not null
                                ? BuiltInSubAgentTemplates.CreateWorkflowControllerTemplates(
                                    enrichedCatalog,
                                    () => agentFactory(providerId)
                                )
                                : BuiltInSubAgentTemplates.CreateWorkflowControllerTemplates(() =>
                                    agentFactory(providerId)
                                );

                            var opts = new SubAgentOptions
                            {
                                Templates = controllerTemplates,
                                MaxConcurrentSubAgents = BuiltInSubAgentTemplates.DefaultMaxConcurrentSubAgents,
                                // Delegates are part of the same conversation tree, so the same client-tool
                                // policy reaches them.
                                IncludeAskUserQuestionTool = questionToolEnabled,
                                IncludeNotifyClientTool = notifyClientToolEnabled,
                                // Structural transparency guard: keep the controller's own workflow-state/launch
                                // tools OUT of the snapshot its delegates inherit, so an inherit-all delegate
                                // template can never drive/mutate the workflow it is a task of. The transparent
                                // domain tools are merged in separately via ExternalInheritableTools (below).
                                NonInheritedToolNames =
                                [
                                    .. WorkflowToolProvider.AllToolNames,
                                    .. StartWorkflowToolProvider.ToolNames,
                                ],
                                // Controller delegates take the plain template path, but their final model can
                                // still differ by canonical type policy or workflow-unit tier. Shape reasoning
                                // only after that model wins, using its own transport rather than a dictionary
                                // pre-shaped for the controller.
                                PlainPathCharacteristicsAgentFactory = characteristics =>
                                {
                                    var selectedModel = string.IsNullOrWhiteSpace(characteristics.ModelId)
                                        ? providerId
                                        : characteristics.ModelId;
                                    var reasoning = BuildControllerReasoningExtraProperties(
                                        providerRegistry,
                                        selectedModel,
                                        selectedModel,
                                        characteristics.Effort ?? ReasoningEffort.High
                                    );
                                    return new SubAgentProviderAgent(agentFactory(selectedModel), reasoning)
                                    {
                                        OwnsAgent = true,
                                        ShapedEffort = ReadShapedReasoningEffort(reasoning),
                                    };
                                },
                                // Route a delegate's modelIntelligence tier (forwarded by the controller from the
                                // composed unit) to a concrete model via the same host tier ladder. Controller
                                // delegates take the PLAIN path, so a tier that resolves to a CROSS-transport model
                                // (e.g. a Responses model under an Anthropic-transport controller) needs a
                                // transport-correct provider built for THAT model — supplied via TierAgentFactory
                                // (the DI per-id agent factory) — instead of the controller's own transport. A
                                // no-tier or same-transport delegate is unaffected (it keeps InheritedReasoning).
                                TierModelResolver = tier =>
                                    sp.GetRequiredService<SubAgentModelResolver>().ResolveClimbing(null, tier),
                                TierAgentFactory = agentFactory,
                                // Guard the controller delegate's free-form `model` override: the plain path
                                // sends `defaultOptions.ModelId` straight to the controller's transport, so an
                                // invented/mis-filled id (e.g. "gpt-5", or the subagent_type "general-purpose")
                                // hard-fails with a provider BadRequest and burns a spawn + retries. Validate it
                                // against the discovered Copilot catalog (drop unknown → inherit the controller
                                // model) and list the valid ids in the tool descriptor so the controller stops
                                // inventing them.
                                ModelOverrideValidator = sp.GetRequiredService<SubAgentModelResolver>().IsKnownModel,
                                AvailableModelIds = sp.GetRequiredService<SubAgentModelResolver>().AvailableModelIds,
                                // #623 applies at every spawn depth, and workflow delegates are a
                                // depth: carry the mode's resolved required tools onto the
                                // controller's spawns, and keep the warning floor active there too.
                                RequiredToolNames = subAgentOptions?.RequiredToolNames,
                                TaskToolNames = ModeSubAgentRequiredTools.TaskToolNames,
                                TaskAssignmentProbe = name => HasOpenTaskAssignedTo(taskManager, name),
                            };

                            // Persist nested delegate transcripts (subagent-{agentId}) to the shared store so a
                            // nested workflow tab survives a page reload (live streaming works regardless).
                            return ApplyDefaultSubAgentStore(
                                outputTokenPolicy.ApplyDelegated(
                                    ApplyConversationSubAgentPolicyToController(opts, subAgentOptions)
                                ),
                                conversationStore
                            );
                        }

                        // Reused across an in-place switch, because this manager OWNS the conversation's
                        // running workflows and their controller loops — the state the whole branch
                        // exists to keep. Its tool surface is re-wrapped over the new registry below, so
                        // the model still sees exactly what the new mode selects.
                        //
                        // KNOWN STALENESS, accepted deliberately: the controller model and the delegate
                        // options below are fixed at construction, so after a MODEL switch a new
                        // StartWorkflowAgent run defaults to the pre-switch controller model unless the
                        // call names a preferred provider. Rebuilding to refresh them would end the runs
                        // in flight, which is strictly the worse trade.
                        var workflowManager =
                            keptWorkflowManager
                            ?? new WorkflowManager(
                                controllerAgentFactory: subAgentFactory,
                                controllerSubAgentOptions: BuildControllerOptions(normalizedProviderId),
                                completionNotifier: async (notify, notifyCt) =>
                                {
                                    // Late-bound to `agent` (assigned just below). Re-injects the async workflow's
                                    // completion as a NotifyMessage into the conversation. WorkflowManager wraps
                                    // this call in its own try/catch, so a SendAsync on an already-disposed loop
                                    // (conversation torn down before the workflow finished) is tolerated — logged,
                                    // never fatal.
                                    var conversation = agent;
                                    if (conversation is not null)
                                    {
                                        // The delivery itself lives in WorkflowCompletionNotifier rather than
                                        // here (#418). It is the accept path least likely to be looked for — a
                                        // workflow finishing long after the turn that started it, onto an idle
                                        // conversation — and a lambda in the composition root is a path no test
                                        // can reach. The pool is resolved lazily rather than captured: this
                                        // delegate is built INSIDE the pool's own agent factory, so a direct
                                        // dependency would close a DI construction cycle (same reason, and same
                                        // shape, as the transcript mirror's pool lookup above). It only runs once
                                        // a workflow has completed, long after both singletons exist.
                                        await WorkflowCompletionNotifier.DeliverAsync(
                                            sp.GetRequiredService<MultiTurnAgentPool>(),
                                            threadId,
                                            conversation,
                                            notify,
                                            notifyCt
                                        );
                                    }
                                },
                                maxConcurrentWorkflows: maxConcurrentWorkflows,
                                controllerDefaultOptions: outputTokenPolicy.ApplyDelegated(
                                    new GenerateReplyOptions
                                    {
                                        ModelId = controllerModelId,
                                        // Always the 5-minute cache: only the root loop reads the per-model
                                        // 1-hour setting. The controller's delegates inherit this.
                                        PromptCaching = PromptCachingMode.Auto,
                                        // The controller loop inherits the parent's reasoning (Option A: fixed High
                                        // floor), shaped for its OWN model so the orchestrator thinks instead of
                                        // running un-nudged. A per-run preferred-model override reshapes this in
                                        // WorkflowManager.StartAsync via the profile's ControllerReasoningExtraProperties.
                                        ExtraProperties = BuildControllerReasoningExtraProperties(
                                            providerRegistry,
                                            controllerModelId,
                                            normalizedProviderId
                                        ),
                                    }
                                ),
                                logger: loggerFactory.CreateLogger<WorkflowManager>(),
                                // Fold a StartWorkflowAgent run's controller + task usage into THIS conversation's
                                // total. Late-bound because the WorkflowManager is created before the root `agent`
                                // loop (whose UsageSink is the conversation's ledger) exists.
                                rootUsageSink: () =>
                                {
                                    var conversation = agent;
                                    return conversation?.UsageSink;
                                },
                                // Transparency (Rules 1 & 2): a run's delegate sub-agents inherit THIS conversation's
                                // tools — the launching conversation is the first non-WorkflowAgent ancestor, and its
                                // SubAgentManager snapshot is already the sandbox tools MINUS the workflow/launch
                                // tools. Late-bound for the same reason as rootUsageSink.
                                inheritedToolSnapshot: () => agent?.SubAgentManager?.GetInheritableToolSnapshot(),
                                // Persist the controller loop's OWN conversation (the workflow agent's orchestration
                                // turns) to the shared store under the workflow-{id} thread so the ⚙ workflow tab is
                                // viewable after the run completes. Non-owning so controller teardown never disposes
                                // the shared store.
                                controllerConversationStore: new NonOwningConversationStore(conversationStore),
                                // A StartWorkflowAgent run may pass a preferred provider; build its controller agent
                                // AND delegate templates on that provider. Validation happens on the tool (below);
                                // this factory trusts the id. Must be agentFactory-buildable (openai/anthropic/test/
                                // test-anthropic/discovered Copilot) — CLI providers throw ProviderUnavailableException,
                                // surfaced as invalid_provider by the validator.
                                controllerProfileByProvider: providerId => new WorkflowControllerProfile(
                                    () => agentFactory(providerId),
                                    BuildControllerOptions(providerId),
                                    // Shape the parent's inherited thinking (Option A: High floor) for THIS run's
                                    // provider/model so a preferred-provider controller reasons on the correct
                                    // transport. For Copilot, providerId == model id; non-Copilot falls back to the
                                    // provider-id reasoning mapping.
                                    BuildControllerReasoningExtraProperties(providerRegistry, providerId, providerId),
                                    // Provider switch must also replace the launching provider's default model.
                                    // For discovered Copilot providers the provider id is the raw model id; for
                                    // family providers this is the same id the host's agent factory accepts.
                                    outputTokenPolicy.ApplyDelegated(
                                        new GenerateReplyOptions
                                        {
                                            ModelId = providerId,
                                            PromptCaching = PromptCachingMode.Auto,
                                        }
                                    )
                                ),
                                // Scope the controller's persistence thread to THIS conversation so a human-chosen
                                // (non-unique) workflowId can never map two different conversations onto the same
                                // shared-store thread and inherit each other's controller history. The conversation
                                // id is already unique/time-based, so the scoped thread is deterministic and resume
                                // reconstructs it. Late-bound for the same reason as rootUsageSink (the manager is
                                // built before the root `agent` loop exists).
                                launchConversationId: () => agent?.ThreadId,
                                lifecycleServices: lifecycleServices
                            );

                        // Narrowed to the names the mode selected, so a mode that asks for
                        // StartWorkflowAgent alone does not also receive the three status tools.
                        _ = filteredRegistry.AddProvider(
                            ScopeWorkflowProvider(
                                new StartWorkflowToolProvider(
                                    workflowManager,
                                    validatePreferredProvider: p =>
                                        !providerRegistry.IsKnown(p) ? $"Unknown provider '{p}'."
                                        : !providerRegistry.IsAvailable(p) ? $"Provider '{p}' is not available."
                                        : null,
                                    // Admits the run's controller as a hierarchy node under the LAUNCHING
                                    // agent. Passed as a thunk (not a value) purely for symmetry with the
                                    // other late-bound launch inputs above; the handle is already built.
                                    callerCollaboration: () => rootCollaboration
                                ),
                                caps
                            )
                        );
                        ownedResources.Add(workflowManager);
                        reusableResources[WorkflowManagerResourceKey] = workflowManager;

                        // Publish this conversation's WorkflowManager so /subagents + the sub-agent WebSocket
                        // can surface its runs as tabs. Safe to leave a stale entry: WorkflowManager.DisposeAsync
                        // clears its runs, so ListRuns/TryGetRunLoop return empty/false after teardown, and the
                        // entry is overwritten if the conversation's agent is recreated.
                        sp.GetRequiredService<WorkflowRunRegistry>().Register(threadId, workflowManager);

                        // Keep the launch tools (and, for Workflow Author mode, the direct authoring/state
                        // tools too) out of sub-agent inheritance so a spawned sub-agent can't launch a
                        // nested workflow or mutate the parent's runtime out from under it.
                        if (subAgentOptions is not null)
                        {
                            subAgentOptions = AddWorkflowNonInheritedTools(subAgentOptions);
                        }
                    }
                    else if (keptWorkflowManager is not null)
                    {
                        KeepDormant(WorkflowManagerResourceKey, keptWorkflowManager);
                        loggerFactory
                            .CreateLogger<Program>()
                            .LogInformation(
                                "Mode {ModeName} does not select the workflow launch tools; thread {ThreadId} keeps "
                                    + "its WorkflowManager dormant with its runs intact",
                                mode.Name,
                                threadId
                            );
                    }

                    // Let THIS conversation's agent read the transcript of an agent it is above (#244) —
                    // the tool counterpart of the /agents/{id}/transcript route, resolving access through
                    // the same AgentHierarchyService so the two cannot disagree. Every spawned agent gets
                    // its own reader-bound instance too, so an ancestor deeper than the root can exercise
                    // the same visibility over the children IT spawned.
                    if (rootCollaboration is not null)
                    {
                        subAgentOptions = RegisterAgentTranscriptTool(
                            filteredRegistry,
                            subAgentOptions,
                            new AgentHierarchyService(
                                sp.GetRequiredService<MultiTurnAgentPool>(),
                                sp.GetRequiredService<WorkflowRunRegistry>(),
                                conversationStore,
                                sp.GetRequiredService<ILogger<AgentHierarchyService>>(),
                                sp.GetRequiredService<SubAgentScanCoverageCache>()
                            ),
                            threadId,
                            rootCollaboration.AgentId
                        );
                    }

                    // Persist spawned sub-agent transcripts (keyed per subagent-{agentId} thread) to the
                    // sample's shared conversation store so a focused child can be replayed via the
                    // existing conversation-messages endpoint. Only fills the fallback when unset, so a
                    // template-specified store still wins.
                    if (subAgentOptions is not null)
                    {
                        // stampProvenance: the child's parent thread and roster snapshot are resolved by
                        // the SPAWNING manager (#275), not captured here at the root — so a grandchild is
                        // attributed to its real parent instead of this root conversation.
                        subAgentOptions = ApplyDefaultSubAgentStore(
                            subAgentOptions,
                            conversationStore,
                            stampProvenance: true
                        );
                    }

                    // Hoisted out of the constructor call because the two branches below must hand the
                    // loop the SAME two values: what a switch changes is precisely the prompt and the
                    // per-turn options, so computing them twice is how they drift.
                    //
                    // The caller's own instructions (the code-review daemon's methodology, output
                    // contract and sub-agent-dispatch protocol), recorded at provision and appended
                    // LAST. Composed HERE, at the point of use, rather than where the workspace suffix
                    // is built: the degraded-sandbox branch above rebuilds effectiveMode from the bare
                    // `mode`, so anything folded in earlier is silently dropped on exactly the runs that
                    // are already going wrong. This is the host's RAW prompt either way — the loop adds
                    // its identity preamble and compaction note itself, on both paths.
                    //
                    // A tool-tiered root lists only some tools, yet the mode prompt may name others as mandatory: one
                    // fixed line, which no rotation changes, points it at SearchTool and ExecuteTool. Every other build
                    // keeps the prompt byte for byte.
                    var composedSystemPrompt = SystemPromptAugmenter
                        .ComposeAsync(
                            conversationStore,
                            threadId,
                            tierStage.OffersExecuteTool
                                ? effectiveMode.SystemPrompt + "\n\n" + CapabilityTiers.ExecuteToolPromptLine
                                : effectiveMode.SystemPrompt,
                            logger: loggerFactory.CreateLogger("LmStreaming.Sample.SystemPromptCompose")
                        )
                        .GetAwaiter()
                        .GetResult();
                    var loopDefaultOptions = outputTokenPolicy.ApplyPrimary(
                        new GenerateReplyOptions
                        {
                            ModelId = modelId,
                            BuiltInTools = filteredBuiltInTools,
                            RequestResponseDumpFileName = requestResponseDumpFileName,
                            PromptCaching = PromptCacheSettings.ModeForModel(
                                sp.GetRequiredService<IConfiguration>(),
                                modelId
                            ),
                            ExtraProperties = extraProperties,
                        },
                        useDelegatedFallback: normalizedProviderId is "openai"
                    );

                    // Only a sandbox chat has a place to save large tool output (#930 item 2). Built once
                    // so a new loop and an in-place switch cannot disagree.
                    var toolOutputSpill = sandboxSession is null
                        ? null
                        : new ToolOutputSpillOptions
                        {
                            Store = new SandboxToolOutputStore(
                                sp.GetRequiredService<IWorkspaceFileBrowser>(),
                                threadId,
                                string.IsNullOrWhiteSpace(workspaceId)
                                    ? SandboxSessionRegistry.DefaultWorkspaceId
                                    : workspaceId,
                                loggerFactory.CreateLogger<SandboxToolOutputStore>()
                            ),
                            MaxInlineBytes = toolOutputMaxInlineBytes,
                        };

                    if (liveLoop is not null)
                    {
                        // THE IN-PLACE SWITCH. Everything the conversation owns — the SubAgentManager and
                        // its running children, the armed waits, the queued turn, the subscribers, the
                        // history, the usage ledger, the compaction checkpoint — stays put; only the
                        // provider, the tool surface, the prompt and the options move. The registry is
                        // deliberately the freshly built one holding HOST tools only: the loop re-adds its
                        // own built-ins to it exactly as its constructor did.
                        if (
                            liveLoop.Reconfigure(
                                new AgentReconfiguration(
                                    providerAgent,
                                    filteredRegistry,
                                    composedSystemPrompt,
                                    loopDefaultOptions,
                                    IncludeAskUserQuestionTool: questionToolEnabled,
                                    IncludeNotifyClientTool: notifyClientToolEnabled,
                                    SubAgentOptions: subAgentOptions,
                                    LoggerFactory: loggerFactory,
                                    // This builder made providerAgent for this switch alone, and no child
                                    // receives the instance (ApplyCharacteristicsAgentFactory and the
                                    // template source's rebind hand children fresh agents, even on the
                                    // parent-fallback path). Compaction rebinds to the new one and the
                                    // busy refusal means no turn is mid-stream on the old one, so the
                                    // loop may dispose the provider this switch supersedes.
                                    OwnsProviderAgent: true
                                )
                                {
                                    ToolOutputSpill = toolOutputSpill,
                                }
                            ) == ReconfigureOutcome.RefusedBusy
                        )
                        {
                            // A run started between the pool's busy observation and this call. Same
                            // condition, same answer: refuse rather than fall back to a recreate that
                            // would destroy the run now in flight.
                            throw new AgentBusyException(threadId);
                        }

                        providerAgentAdopted = true;

                        // The live loop runs on this build from here, so its tiers do too.
                        tierStage.CommitAsync(CancellationToken.None).GetAwaiter().GetResult();
                    }
                    else
                    {
                        agent = new MultiTurnAgentLoop(
                            providerAgent,
                            filteredRegistry,
                            threadId,
                            // The designated constructor (the only one taking `compaction:`); both client tools
                            // stay registered exactly as before unless ClientTools:AskUserQuestion turns the
                            // question tool off for an unattended host, or the conversation is headless.
                            includeAskUserQuestionTool: questionToolEnabled,
                            includeNotifyClientTool: notifyClientToolEnabled,
                            systemPrompt: composedSystemPrompt,
                            defaultOptions: loopDefaultOptions,
                            // LmStreaming.Sample allows longer agentic runs than the library's 50-turn
                            // default: workspace/tool-heavy conversations routinely need more turns before
                            // the run hits its cap.
                            maxTurnsPerRun: 150,
                            outputChannelCapacity: outputChannelCapacity,
                            store: conversationStore,
                            logger: loggerFactory.CreateLogger<MultiTurnAgentLoop>(),
                            subAgentOptions: subAgentOptions,
                            subAgentTemplateSource: sharedSubAgentSource,
                            loggerFactory: loggerFactory,
                            persistRunLedger: true,
                            // Estimated public cost per model for conversation-wide usage accounting (#196).
                            // Null-resolving for models without a configured rate (cost shows "unavailable").
                            pricingResolver: pricingResolver,
                            // Enable the Wait/CancelWait/ListWaits park-and-wake tools plus the sample
                            // trigger sources (file_tail/schedule/subagent, and sandbox-gated process) for the
                            // MOCK providers only. Real providers are left untouched (triggerOptions: null) so
                            // OpenAI/Anthropic/Copilot behavior stays byte-for-byte unchanged and the sample
                            // exercises deferred-tool park/resume deterministically via the mock
                            // instruction-chain. Broader rollout (enabling triggers for real providers behind a
                            // flag) is tracked in #161.
                            triggerOptions: isTestMode ? triggerOptions : null,
                            lifecycleServices: lifecycleServices,
                            // Null unless the host opted in (#244). Passing it here is the entire opt-in for the
                            // subtree: the loop registers itself as the root node and forwards the same handle to
                            // the SubAgentManager it builds, so every descendant shares one directory and one
                            // ledger. Null keeps the legacy tool schemas and per-manager limits.
                            collaboration: rootCollaboration,
                            // Null unless the Compaction section puts some route above Off (#721). The window
                            // comes from the same capacity resolver the context panel reads; spawned children
                            // inherit this setup through SubAgentOptions.Compaction. The checkpoint hook rotates
                            // skill tiers; this conversation's tiers instance answers false while inert.
                            compaction: CompactionHostSetup.Create(
                                compactionOptions,
                                capacityResolver,
                                normalizedProviderId
                            )
                                is { } compactionSetup
                                ? compactionSetup with
                                {
                                    OnCheckpointActivated = capabilityTiers.OnCheckpointActivatedAsync,
                                }
                                : null,
                            // Experimental: null when the ElapsedTimeNotice section is disabled, which leaves
                            // the turn loop exactly as before. ConversationsController.GetMessages hides the
                            // persisted notice rows from the browser on reload.
                            elapsedTimeNotice: ElapsedTimeNoticeHostSetup.Create(elapsedTimeNoticeOptions)
                        )
                        {
                            // Push a parked AskUserQuestion to every open tab over /ws/events, from this
                            // root and from every sub-agent it spawns at any depth. Supplied here rather
                            // than to the pool because the loop is what this host constructs; an init
                            // property rather than a constructor argument because LmMultiTurn ships as a
                            // package whose constructor shape is pinned.
                            PendingQuestionObserver = sp.GetRequiredService<PendingQuestionHub>(),
                            ToolOutputSpill = toolOutputSpill,
                            // providerAgent was built for this loop alone and no child is ever handed the
                            // instance (see ApplyCharacteristicsAgentFactory), so the loop owns it: the first
                            // in-place switch, or the loop's teardown if there is none, disposes it once.
                            OwnsProviderAgent = true,
                        };
                        providerAgentAdopted = true;
                    }

                    // EVERYTHING BELOW RUNS ONCE PER CONVERSATION, NOT ONCE PER SWITCH. It wires the
                    // board, the collaboration roster and the board-driven notifications onto the loop,
                    // and every piece of it subscribes to `taskManager.OnChanged`. A reconfigured loop
                    // already has all of it; re-running it would add a second copy of every subscriber,
                    // so the second switch would publish, persist and nudge each board change twice. What
                    // it builds is owned by the conversation's scope, so it lives exactly as long as the
                    // conversation rather than as long as the configuration that happened to build it.
                    if (liveLoop is null)
                    {
                        // #676: whatever the LAST process wrote about this root's agents is reconciled into
                        // this collaboration, and the roster plus its open reply-bearing obligations are then
                        // written down as the directory changes. Attached HERE, after the loop's constructor
                        // has registered the root as live, so the restart trace cannot report the live root
                        // as a casualty. In ownedResources so the same teardown that flushes the board —
                        // eviction, provider/mode swap, shutdown — flushes the last roster too. Sync-over-
                        // async matches the board hydration and sandbox wiring in this same factory.
                        if (rootCollaboration is not null)
                        {
                            _ = scope.Own(
                                CollaborationIdentityWiring
                                    .AttachAsync(
                                        rootCollaboration,
                                        conversationStore,
                                        loggerFactory.CreateLogger("LmStreaming.Sample.CollaborationIdentity")
                                    )
                                    .GetAwaiter()
                                    .GetResult()
                            );
                        }

                        // #672: the board stops taking an assignee's word for who they are. Every path that
                        // writes an owner asks the collaboration directory to turn the name into an agent
                        // identifier, so ownership is compared on one stable string rather than on whatever
                        // text a model typed. Attached AFTER the reconciliation above, so an agent a restart
                        // took away is already tombstoned and reads as not-live rather than as never having
                        // existed — and after board hydration, which restores owners directly and must not be
                        // re-validated against a directory that no longer holds last process's agents.
                        // Nothing is wired when the host has not opted into collaboration: with no resolver
                        // the board behaves exactly as it did before.
                        if (rootCollaboration is not null)
                        {
                            TodoBoardIdentityWiring.Attach(taskManager, rootCollaboration, threadId);
                        }

                        // PR 2 of the todo-board plan (#583): every successful task-tool mutation pushes a
                        // live conversation_todo frame to this conversation's subscribers, exactly as the
                        // usage ledger's aggregate-changed callback feeds the usage banner. Wired HERE, after
                        // the loop exists, because the TaskManager was registered on the conversation
                        // registry long before the loop it publishes through could be constructed. The
                        // snapshot is stamped with the ROOT conversation's threadId (and the loop re-stamps
                        // its own regardless): sub-agents mutate this same shared instance, and a frame
                        // carrying a subagent-* id would be silently dropped by the client. Coalescing is
                        // structural — one frame per tool call — so a bulk-initialize of 30 tasks is one
                        // frame, not 30, with no timer, matching the usage push's no-timer pattern.
                        // Durability rides the same hook (#586 review F-005): the pool's read-path
                        // write-through only fires when someone ASKS for the board, so a board mutated and
                        // then evicted/swapped would be lost without a change-driven save. The writer
                        // coalesces bursts (capture-at-write-time, no timer, same engine as the usage
                        // ledger's writer) and, because it sits in ownedResources, the pool entry's
                        // teardown — eviction, provider/mode swap, shutdown — flushes the last change
                        // before the entry disappears. It never persists an empty board and never mints a
                        // metadata row for a thread that has none.
                        var todoBoardWriter = new TodoBoardPersistenceWriter(
                            conversationStore,
                            threadId,
                            () => taskManager.GetTodoBoardSnapshot(threadId),
                            loggerFactory.CreateLogger<TodoBoardPersistenceWriter>()
                        );
                        _ = scope.Own(todoBoardWriter);

                        var todoPublisher = agent;
                        // The capture is passed as a DELEGATE and runs inside PublishTodoBoardFrame's
                        // guard: #587 made GetTodoBoardSnapshot deliberately partial (an unmapped status
                        // member throws), and a capture evaluated here would blow past the publish guard
                        // into the task tool's last-resort catch, taking Schedule() down with it — exactly
                        // the silent failure #587 changed the code to prevent. The logger gives that
                        // last-resort catch a voice for whatever else a subscriber might throw.
                        taskManager.Logger = loggerFactory.CreateLogger<TaskManager>();

                        // Stamps the board with the conversation it belongs to, so the TodoBoardIdVanished
                        // warning (#621 Part B) names the thread that lost a row. The tool methods are the
                        // model-facing surface and cannot carry a host argument, so the id lives on the
                        // instance rather than travelling per call the way GetTodoBoardSnapshot's does.
                        taskManager.ThreadId = threadId;
                        taskManager.OnChanged += () =>
                        {
                            todoPublisher.PublishTodoBoardFrame(() => taskManager.GetTodoBoardSnapshot(threadId));
                            todoBoardWriter.Schedule();
                        };

                        // Bug 19: a bulk-initialize clear used to be total and unrecoverable — completed
                        // rows, notes and artifacts included. The board hands over what it is about to drop
                        // and this is where it becomes durable, under its OWN metadata key so the very next
                        // board write (scheduled by the OnChanged above, for the cleared board) cannot
                        // overwrite it. Fire-and-forget rather than through the coalescing writer: a clear
                        // is a one-off event with its own payload, while that writer re-captures the LIVE
                        // board at write time and would persist the cleared one. Failures are logged and
                        // never surfaced as a tool error — the rows are already gone, and failing the call
                        // would only send the model round again.
                        var todoArchiveLogger = loggerFactory.CreateLogger("TodoBoardArchive");
                        taskManager.OnCleared += cleared =>
                        {
                            var entry = cleared with { ThreadId = threadId };
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await ConversationTodoArchiveProjection.AppendAsync(conversationStore, entry);
                                }
                                catch (Exception ex)
                                {
                                    todoArchiveLogger.LogWarning(
                                        ex,
                                        "Failed to archive the cleared todo board for thread {ThreadId}; {RowCount} root rows are not recoverable",
                                        threadId,
                                        entry.Tasks.Count
                                    );
                                }
                            });
                        };

                        // PR 6 of the todo-board plan (#583): the board talks back. Assignment notices
                        // (N1, on by default) and budgeted stalled-agent nudges (N2-N4, default OFF) ride
                        // the SAME OnChanged multicast the frame publisher and the durable writer use —
                        // the F-007 slot fix is what makes a third subscriber possible at all. The service
                        // is constructed AFTER hydration on purpose: whatever FromSnapshot restored is its
                        // baseline, so a recreate/restart cannot re-notify every pre-existing assignee.
                        var todoNudgeOptions = TodoNudgeOptions.FromConfiguration(builder.Configuration);
                        if (todoNudgeOptions.AnyNudgeEnabled)
                        {
                            var nudgeAgent = agent;
                            var nudgeService = new TodoNudgeService(
                                todoNudgeOptions,
                                taskManager.GetTasks,
                                // A name that resolves to a live sub-agent is nudged there; anything else
                                // would land in the root conversation and is gated on the explicit opt-in.
                                name => TodoNotificationDelivery.ResolveTargetKind(nudgeAgent.SubAgentManager, name),
                                // #690: delivered through the manager's lifecycle path, never straight at the
                                // child's loop — a finished child's loop still accepts input but its owned
                                // provider is gone, so a direct send starts a run that dies on its first call.
                                (name, message, ct) =>
                                    TodoNotificationDelivery.DeliverAsync(
                                        nudgeAgent,
                                        nudgeAgent.SubAgentManager,
                                        name,
                                        message,
                                        ct
                                    ),
                                TimeProvider.System,
                                loggerFactory.CreateLogger<TodoNudgeService>()
                            );
                            taskManager.OnChanged += nudgeService.OnBoardChangedHook;

                            // The stall tiers need run boundaries, which only the pump observes — so it
                            // exists only when a stall tier is on (shipped default: it is not built).
                            if (todoNudgeOptions.AnyStallNudgeEnabled)
                            {
                                _ = scope.Own(
                                    new TodoNudgeEventPump(
                                        nudgeAgent,
                                        nudgeService,
                                        agentId =>
                                        {
                                            var snapshot = nudgeAgent
                                                .SubAgentManager?.ListAgents()
                                                .FirstOrDefault(s =>
                                                    string.Equals(s.AgentId, agentId, StringComparison.Ordinal)
                                                );
                                            return snapshot is null
                                                ? null
                                                : new TodoNudgeSubAgentRun(
                                                    snapshot.Name ?? snapshot.AgentId,
                                                    Errored: snapshot.Status == SubAgentStatus.Error,
                                                    Cancelled: snapshot.Status == SubAgentStatus.Stopped
                                                );
                                        },
                                        loggerFactory.CreateLogger<TodoNudgeEventPump>()
                                    )
                                );
                            }
                        }

                        // #609 (part of #606 item 3): subtree-scoped change digests. A separate service
                        // from the nudges ON PURPOSE — digests are informational fan-out with no budget,
                        // and the NudgeRootConversation gate must NOT apply (the root always hears; that
                        // is the feature). It rides the same OnChanged multicast and reuses the nudge
                        // wiring's target-resolution and delivery idioms, but shares none of its state.
                        // Constructed AFTER hydration for the same reason the nudge service is: whatever
                        // FromSnapshot restored is baseline, so a recreate/restart digests nothing.
                        var todoDigestOptions = TodoDigestOptions.FromConfiguration(builder.Configuration);
                        if (todoDigestOptions.AnyDigestEnabled)
                        {
                            var digestAgent = agent;
                            var digestService = new TodoDigestService(
                                todoDigestOptions,
                                taskManager.GetTasks,
                                name => TodoNotificationDelivery.ResolveTargetKind(digestAgent.SubAgentManager, name),
                                // A null name is the primary digest's address: the root conversation. Same
                                // manager-routed delivery as the nudges (#690) for a sub-agent target.
                                (name, message, ct) =>
                                    TodoNotificationDelivery.DeliverAsync(
                                        digestAgent,
                                        digestAgent.SubAgentManager,
                                        name,
                                        message,
                                        ct
                                    ),
                                TimeProvider.System,
                                loggerFactory.CreateLogger<TodoDigestService>()
                            );
                            taskManager.OnChanged += digestService.OnBoardChangedHook;
                            // Owned so teardown disposes the debounce timer with the conversation.
                            _ = scope.Own(digestService);
                        }
                    }

                    // Owned so the pool's entry teardown ends the conversation's board wiring, AND
                    // offered back by key so the NEXT configuration of this conversation takes it over
                    // instead. The pool disposes only what the next result leaves out.
                    ownedResources.Add(scope);
                    reusableResources[ConversationToolScope.ResourceKey] = scope;

                    // A fresh loop becomes the conversation's with this result; an in-place one committed above.
                    if (liveLoop is null)
                    {
                        tierStage.CommitAsync(CancellationToken.None).GetAwaiter().GetResult();
                    }

                    return new MultiTurnAgentPool.AgentCreationResult(
                        agent,
                        ownedResources.Count == 0 ? null : ownedResources
                    )
                    {
                        StagedBinding = stagedBinding,
                        // The same instance the per-conversation registry's task tools close over, and
                        // the same one every sub-agent inherits through the parent handler map — one
                        // board per conversation, attributed later (PR 4) rather than split per agent.
                        TodoBoard = taskManager,
                        // The conversation's one tiers instance (keyed by its tool scope), so a discovery reaches it.
                        Capabilities = capabilityTiers,
                        ReusableResources = reusableResources,
                    };
                }
                catch
                {
                    // Dispose owned resources (MCP clients) if agent construction fails — but never the
                    // ones this attempt only borrowed from the live conversation (see `carriedOver`).
                    DisposeOwnedResources([.. ownedResources.Where(resource => !carriedOver.Contains(resource))]);

                    // A provider agent no loop took (a switch refused as busy, or a failure before the
                    // loop existed) belongs to nobody else, and with fallback it holds several agents.
                    if (!providerAgentAdopted)
                    {
                        DisposeUnadoptedProviderAgent(providerAgent);
                    }

                    throw;
                }
            }),
            providerRegistry: providerRegistry,
            conversationStore: conversationStore,
            logger: loggerFactory.CreateLogger<MultiTurnAgentPool>(),
            // The registry is the binding sink: the pool publishes/clears each conversation's
            // sandbox-established binding through it as part of the agent-entry commit/removal (WI #195).
            bindingSink: sandboxRegistryForCleanup,
            liveSessionResolver: (binding, ct) =>
                sandboxRegistryForCleanup.GetOrCreateLiveSessionAsync(binding.WorkspaceRef, ct, binding.Credential),
            lifecycleServices: hostLifecycleServices
        );

        // When a thread is fully removed (NOT recreated for a mode-switch — that preserves the
        // same threadId), drop its session→thread membership so the context-discovery injector
        // stops trying to enqueue messages into the disposed agent. The registry can't observe
        // sessionId from the threadId alone, so we walk the small per-session sets.
        pool.ThreadRemoved += threadId =>
        {
            // Best-effort: the registry's UnregisterThread is itself best-effort + idempotent,
            // and a session id we don't know about is a no-op. We don't have the sessionId in
            // hand, so the cleanest contract is to ask the registry to scrub.
            sandboxRegistryForCleanup.UnregisterThreadFromAllSessions(threadId);
            // A dedicated sandbox is NOT deleted here: an idle unload must leave it paired with its conversation, to
            // retire on the gateway (it stops an idle container by itself) and be reused by the next load. Deleting
            // the conversation deletes it (ConversationsController.Delete). A gateway DELETE also wipes the
            // workspace's command output for every other sandbox on it (SBX#372).
            workflowRunRegistry.Remove(threadId);
            // Drop the remembered descendant graph too (#251): the pool is not a dependency of the
            // scanner (that would be a construction cycle), so invalidation is wired here instead.
            descendantScanner.Forget(threadId);
            // Stop mirroring it as well (#251). This drops the in-memory writer and its subscription
            // only — the transcript already in the workspace is RETAINED on purpose, since outliving
            // the conversation is the whole point of writing it there.
            transcriptMirror.Evict(threadId);
        };

        return pool;
    });

    // #830: unload conversations with no work in hand, so the pool holds the active set rather than
    // every conversation since start. Settings and the idle rule are on the service.
    _ = builder.Services.AddHostedService<AgentPoolIdleUnloadService>();

    // Workspace plugin-selection migration (prepare-then-replace). Two narrow registrations:
    //
    // 1. The pool is the only component that knows whether a thread has a run in progress, but it is
    //    sealed and enormous, so the migration depends on the one-method IAgentRunActivityProbe it
    //    actually needs — same alias pattern as IWorkspaceFileBrowser above, and the reason the
    //    migration's tests can substitute an activity fake without a real agent pool.
    // 2. The service itself is built by hand rather than by constructor injection because its two
    //    trailing timeout parameters are optional; the built-in container does not honour default
    //    parameter values and would reject the constructor outright.
    _ = builder.Services.AddSingleton<IAgentRunActivityProbe>(sp => sp.GetRequiredService<MultiTurnAgentPool>());
    _ = builder.Services.AddSingleton<IWorkspacePluginSelectionService>(sp => new WorkspacePluginSelectionService(
        sp.GetRequiredService<IWorkspaceStore>(),
        sp.GetRequiredService<WorkspaceCatalogCompatibilityService>(),
        sp.GetRequiredService<SandboxSessionRegistry>(),
        sp.GetRequiredService<IAgentRunActivityProbe>(),
        sandboxOptions,
        // Named so the timing parameters between here and the logger keep their defaults. The logger
        // is the only channel for this service's post-commit residuals — a retirement grace that
        // expired with a run still live, and a reconcile pass that could not finish — none of which
        // fail the request, so without it they would be invisible in production.
        logger: sp.GetRequiredService<ILogger<WorkspacePluginSelectionService>>()
    ));

    // Sandbox env reapply (Task 4 fills in the real logic): STUB registered here so
    // WorkspacesController/ChatModesController can depend on it today.
    _ = builder.Services.AddSingleton<SandboxEnvApplier>();

    // Register the ChatWebSocketManager and the live-connection registry that lets backend
    // services (e.g. deferred auth) push out-of-band frames to connected chat clients.
    _ = builder.Services.AddSingleton<WebSocketConnectionRegistry>();
    _ = builder.Services.AddSingleton<ChatWebSocketManager>();

    // The app-wide pending-question channel behind /ws/events. Registered unconditionally: it is
    // inert until an agent loop reports a parked AskUserQuestion, and a client that never opens the
    // socket costs it one idle pump. Conversation sockets are per-thread, so a question raised in a
    // conversation the user is not looking at has no socket of its own to arrive on — this is that
    // socket. See PendingQuestionHub for why polling could not close the same gap. Its list of waiting
    // questions lives beside the database, like the hierarchy index, so a restart does not forget them.
    var pendingQuestionsPath = Path.Combine(
        conversationDbDir ?? AppContext.BaseDirectory,
        "conversations.pending-questions.json"
    );
    _ = builder.Services.AddSingleton(sp => new PendingQuestionHub(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<ILogger<PendingQuestionHub>>(),
        pendingQuestionsPath
    ));

    var app = builder.Build();
    // UseSerilog made the host's logger the static one while the host was built.
    ownLogger = Log.Logger;

    // Rebuild from authoritative metadata before this host serves indexed hierarchy reads. A test
    // host may replace the store, so initialize the registered instance, not the captured default.
    if (app.Services.GetRequiredService<IConversationStore>() is IndexedConversationStore indexedStore)
    {
        await indexedStore.InitializeAsync();
    }

    // Log startup information
    var logger = app.Services.GetRequiredService<ILogger<Program>>();
    logger.LogInformation(
        "Application started. Environment: {Environment}, WebSocket path: /ws",
        app.Environment.EnvironmentName
    );
    if (transcriptRetentionSettingInvalid)
    {
        logger.LogWarning(
            "{Key} must be a whole number of days from 0 to {MaxDays}; transcript retention stays off",
            WorkspaceTranscriptRetention.RetentionDaysKey,
            int.MaxValue
        );
    }

    // Use Serilog request logging for HTTP requests
    // The message template is overridden for ONE reason (Bug#15): Serilog's default logs {RequestPath}, and
    // the raw workspace route carries its grant — a bearer credential for an hour of read access to one
    // conversation's workspace — as a path SEGMENT. Left alone, every iframe, image and stylesheet fetch
    // would write a live credential to the console and to logs/lmstreaming-{date}.jsonl, which are kept for
    // seven days and are routinely copied into bug reports. {SafeRequestPath} is the same path with that one
    // segment replaced; every other path is unchanged, character for character.
    _ = app.UseSerilogRequestLogging(options =>
    {
        options.MessageTemplate =
            "HTTP {RequestMethod} {SafeRequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
        options.GetLevel = HostLogging.RequestLevel;
        options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
        {
            diagnosticContext.Set("SafeRequestPath", RedactWorkspaceGrant(httpContext.Request.Path.Value));
            diagnosticContext.Set("RequestHost", httpContext.Request.Host.Value ?? string.Empty);
            diagnosticContext.Set("RequestScheme", httpContext.Request.Scheme ?? string.Empty);
            diagnosticContext.Set("UserAgent", httpContext.Request.Headers.UserAgent.ToString() ?? string.Empty);
        };
    });

    // Dedicated app hosts must terminate here, before Vite, static files, chat APIs or SPA fallback.
    _ = app.UseMiddleware<BrowserDebugMiddleware>();
    _ = app.UseMiddleware<SandboxAppMiddleware>();

    // Enable Vite dev server in development
    if (app.Environment.IsDevelopment())
    {
        _ = app.UseViteDevelopmentServer(true);
    }

    // Serve static files (including Vite build output)
    _ = app.UseStaticFiles();

    // CORS BEFORE identity (#346), not with the rest of the LmStreaming middleware below. A CORS
    // preflight is an OPTIONS request with no Authorization header, so an identity middleware in
    // front of it answers 401 and the browser never sends the real request; and a 403 refusal
    // written downstream of it would leave without Access-Control-Allow-Origin, unreadable by the
    // cross-origin SPA the stable refusal code exists for. UseLmStreaming below sees this has
    // already run and registers WebSockets only.
    _ = app.UseLmStreamingCors();

    // P1 slice 1 (#301): authentication, authorization, then the middleware that establishes the
    // request's Principal. Placed after UseStaticFiles so the SPA — including the screen that
    // explains a refusal — stays reachable while signed out, and before the API endpoints so every
    // /api route runs with a principal already resolved.
    _ = app.UseSampleIdentity();

    // Use LmStreaming middleware (enables WebSockets; CORS already registered above)
    _ = app.UseLmStreaming();

    // Map custom WebSocket endpoint for chat using ChatWebSocketManager
    _ = app.Map(
        "/ws",
        async (
            HttpContext context,
            ChatWebSocketManager wsManager,
            IChatModeStore modeStore,
            WebSocketConversationGate conversationGate,
            ILogger<Program> wsLogger,
            CancellationToken cancellationToken
        ) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket connection required", cancellationToken);
                return;
            }

            // Get threadId from query string (optional - absent means "start a new conversation").
            var suppliedThreadId =
                context.Request.Query["threadId"].FirstOrDefault()
                ?? context.Request.Query["connectionId"].FirstOrDefault();

            // Supplied-but-blank is a client error, not an absent id, and is refused here rather than
            // normalised away. ?threadId=%20 used to reach WebSocketConversationGate.AdmitAsync, whose
            // ArgumentException surfaced as a 500 - and did so with Identity:Enforce OFF, where the gate
            // is otherwise a no-op, so a deployment with authorization disabled still had a route that
            // could be made to fault. Minting a GUID for it instead would be worse than the 500: the
            // caller's turns would land in a conversation whose id they never learn. /ws/subagent
            // already answers its own blank ids this way, and one prefix should not have two rules.
            if (suppliedThreadId is not null && string.IsNullOrWhiteSpace(suppliedThreadId))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("threadId must not be blank", cancellationToken);
                return;
            }

            var threadId = suppliedThreadId ?? Guid.NewGuid().ToString();

            // Per-conversation authorization (#419), BEFORE the handshake is accepted and before any
            // of the work below - the recording writer creates files, and a refused caller must not
            // be able to make the host do that. Until this existed the route was a login wall: being
            // somebody was enough to attach to, rehydrate, and freeze ANY thread id (#399).
            // Write, not Read: this socket accepts user turns and takes ownership of the pooled agent.
            if (
                !await conversationGate.AdmitAsync(
                    context,
                    threadId,
                    AchieveAi.LmDotnetTools.LmCore.Identity.AccessAction.Write,
                    cancellationToken
                )
            )
            {
                return;
            }

            // Get modeId from query string (optional, defaults to system default)
            var modeId = context.Request.Query["modeId"].FirstOrDefault();
            var mode = !string.IsNullOrEmpty(modeId) ? await modeStore.GetModeAsync(modeId, cancellationToken) : null;

            // Optional per-conversation provider override. Honored only when the thread has
            // not yet locked in a provider (first message). Persisted threads keep their
            // original provider regardless of what the client sends.
            var providerId = context.Request.Query["providerId"].FirstOrDefault();

            // Optional per-conversation workspace override. Honored only when the thread has not
            // yet locked in a workspace (first message); persisted threads keep their original
            // workspace. Null/empty → "default", identical to today.
            var workspaceId = context.Request.Query["workspaceId"].FirstOrDefault();

            // Defensively normalize an unknown workspace id (stale UI, a deleted workspace, or
            // hostile input) to "default". Otherwise the thread would lock to a non-existent
            // workspace and a sandbox session would be cached/persisted under a bogus id while
            // silently resolving to the default directory.
            if (!string.IsNullOrWhiteSpace(workspaceId))
            {
                var workspaceStore = context.RequestServices.GetRequiredService<IWorkspaceStore>();
                if (await workspaceStore.GetAsync(workspaceId, cancellationToken) is null)
                {
                    wsLogger.LogWarning(
                        "Unknown workspace id {WorkspaceId} requested for thread {ThreadId}; falling back to default.",
                        workspaceId,
                        threadId
                    );
                    workspaceId = null;
                }
            }

            var persistedMetadata = await context
                .RequestServices.GetRequiredService<IConversationStore>()
                .LoadMetadataAsync(threadId, cancellationToken);
            var agentPoolForGate = context.RequestServices.GetRequiredService<MultiTurnAgentPool>();
            var activeModeId = agentPoolForGate.GetAgentMode(threadId)?.Id;
            var persistedModeId =
                persistedMetadata?.Properties?.TryGetValue(
                    MultiTurnAgentPool.ModePropertyKey,
                    out var persistedModeValue
                ) == true
                    ? persistedModeValue switch
                    {
                        string id => id,
                        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } value =>
                            value.GetString(),
                        _ => null,
                    }
                    : null;
            if (
                modeId == SystemChatModes.MiniWebAppBuilderModeId
                || (activeModeId ?? persistedModeId) == SystemChatModes.MiniWebAppBuilderModeId
            )
            {
                var boundWorkspaceId =
                    persistedMetadata?.Properties?.TryGetValue(
                        MultiTurnAgentPool.WorkspacePropertyKey,
                        out var boundValue
                    ) == true
                        ? boundValue switch
                        {
                            string id => id,
                            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } value =>
                                value.GetString(),
                            _ => null,
                        }
                        : null;
                var effectiveWorkspaceId =
                    activeModeId == SystemChatModes.MiniWebAppBuilderModeId
                        ? agentPoolForGate.GetAgentWorkspaceId(threadId)
                    : persistedModeId == SystemChatModes.MiniWebAppBuilderModeId ? boundWorkspaceId
                    : boundWorkspaceId ?? workspaceId ?? SandboxSessionRegistry.DefaultWorkspaceId;
                var appCatalog = context.RequestServices.GetRequiredService<SandboxAppCatalog>();
                var appAuthorizer = context.RequestServices.GetRequiredService<ConversationAuthorizer>();
                if (
                    string.IsNullOrWhiteSpace(effectiveWorkspaceId)
                    || !appCatalog.IsAvailableFor(
                        context.Request.Host.Host,
                        context.Request.IsHttps,
                        appAuthorizer.IsEnforced,
                        context.Request.Host.Port
                    )
                    || !await context
                        .RequestServices.GetRequiredService<ISandboxAppModeReadiness>()
                        .IsReadyAsync(effectiveWorkspaceId, cancellationToken)
                )
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            var recordEnabled =
                app.Environment.IsDevelopment() && IsRecordingEnabled(context.Request.Query["record"].FirstOrDefault());

            StreamWriter? recordWriter = null;
            string? requestResponseDumpFileName = null;
            if (recordEnabled)
            {
                var recordingsDir = Path.Combine(app.Environment.ContentRootPath, "recordings");
                _ = Directory.CreateDirectory(recordingsDir);
                var sessionBaseName = $"{threadId}_{DateTime.UtcNow:yyyyMMddTHHmmss}";

                var wsFileName = $"{sessionBaseName}.ws.jsonl";
                recordWriter = new StreamWriter(
                    Path.Combine(recordingsDir, wsFileName),
                    false,
                    new UTF8Encoding(false)
                );

                requestResponseDumpFileName = Path.Combine(recordingsDir, $"{sessionBaseName}.llm");

                wsLogger.LogInformation(
                    "Recording enabled for thread {ThreadId}. WS file: {WsFile}, LLM dump base: {DumpBase}",
                    threadId,
                    wsFileName,
                    requestResponseDumpFileName
                );
            }

            // Established by IdentityMiddleware, which now guards this route (#342). Null only when
            // enforcement is off AND no development principal could be built; the pool then behaves
            // exactly as it did before #399.
            var ownerUserId = (
                context.Items[IdentityHttpItems.PrincipalKey] as AchieveAi.LmDotnetTools.LmCore.Identity.Principal
            )?.EffectiveUserId;

            var webSocket = await AcceptNegotiatedWebSocketAsync(context);
            wsLogger.LogInformation(
                "WebSocket connection established for thread {ThreadId} with mode {ModeId}",
                threadId,
                mode?.Id ?? "default"
            );

            try
            {
                await wsManager.HandleConnectionAsync(
                    webSocket,
                    threadId,
                    mode,
                    providerId,
                    requestResponseDumpFileName,
                    recordWriter,
                    cancellationToken,
                    workspaceId,
                    ownerUserId
                );
            }
            finally
            {
                if (recordWriter != null)
                {
                    await recordWriter.DisposeAsync();
                }

                if (webSocket.State == System.Net.WebSockets.WebSocketState.Open)
                {
                    await webSocket.CloseAsync(
                        System.Net.WebSockets.WebSocketCloseStatus.NormalClosure,
                        "Server closing",
                        CancellationToken.None
                    );
                }

                webSocket.Dispose();
                wsLogger.LogInformation("WebSocket connection closed for thread {ThreadId}", threadId);
            }
        }
    );

    // Map a SEPARATE WebSocket endpoint for a FOCUSED sub-agent (WI #194). Kept distinct from "/ws" so
    // the parent handler stays byte-compatible: this route resolves the live child through the parent
    // conversation's SubAgentManager (never a pooled "subagent-{id}" thread, which would wrongly be a
    // top-level agent) and streams it. A caller with write on the parent may also message the child, and
    // an unloaded ROOT parent is put back in the pool for them, so its finished sub-agents run again
    // (#868). Every other caller's frames are refused as read_only.
    _ = app.Map(
        "/ws/subagent",
        async (
            HttpContext context,
            ChatWebSocketManager wsManager,
            WebSocketConversationGate conversationGate,
            ILogger<Program> wsLogger,
            CancellationToken cancellationToken
        ) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket connection required", cancellationToken);
                return;
            }

            var parentThreadId = context.Request.Query["parentThreadId"].FirstOrDefault();
            var agentId = context.Request.Query["agentId"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(parentThreadId) || string.IsNullOrWhiteSpace(agentId))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("parentThreadId and agentId are required", cancellationToken);
                return;
            }

            // Per-conversation authorization (#419), BEFORE the handshake is accepted. Two answers,
            // not one: whether the caller may attach to the PARENT at all (refused here), and whether
            // the named child is actually that parent's (withheld from the handler instead, so a
            // child that is not theirs answers identically to a child that does not exist).
            var admission = await conversationGate.AdmitSubAgentAsync(
                context,
                parentThreadId,
                agentId,
                cancellationToken
            );
            if (!admission.Admitted)
            {
                return;
            }

            // As on "/ws": the pool records this owner if the parent has to be rebuilt (#399), which is
            // why only a caller who may write the parent gets a rebuild or a relay (#868).
            var ownerUserId = (
                context.Items[IdentityHttpItems.PrincipalKey] as AchieveAi.LmDotnetTools.LmCore.Identity.Principal
            )?.EffectiveUserId;

            var webSocket = await AcceptNegotiatedWebSocketAsync(context);
            wsLogger.LogInformation(
                "Sub-agent WebSocket connection established for agent {AgentId} on parent {ParentThreadId}",
                agentId,
                parentThreadId
            );

            try
            {
                await wsManager.HandleSubAgentConnectionAsync(
                    webSocket,
                    parentThreadId,
                    agentId,
                    admission.MayReplayPersistedTranscript,
                    admission.MayWrite,
                    cancellationToken,
                    ownerUserId
                );
            }
            finally
            {
                if (webSocket.State == System.Net.WebSockets.WebSocketState.Open)
                {
                    await webSocket.CloseAsync(
                        System.Net.WebSockets.WebSocketCloseStatus.NormalClosure,
                        "Server closing",
                        CancellationToken.None
                    );
                }

                webSocket.Dispose();
                wsLogger.LogInformation("Sub-agent WebSocket connection closed for agent {AgentId}", agentId);
            }
        }
    );

    // An APP-WIDE event socket, deliberately not attached to any one conversation. It carries only
    // pending-question events today:
    //
    //   {"$type":"snapshot","questions":[ <pending>, ... ]}     on connect
    //   {"$type":"question_pending", rootThreadId, agentId, childThreadId, toolCallId, prompt,
    //                                conversationTitle, agentName, raisedAtUtc}
    //   {"$type":"question_settled", rootThreadId, toolCallId}
    //
    // Why a separate route: "/ws" and "/ws/subagent" each bind ONE thread, so a question raised in a
    // conversation the user is not looking at has no open socket to arrive on. The client used to
    // find those by re-reading transcripts on a 30s/5m timer, which is as good as polling can get —
    // `lastUpdated` moves when a run COMPLETES, and a run parked on a question has not completed.
    //
    // Authorization: this route sits under the "/ws" segment, so IdentityMiddleware already demands a
    // principal exactly as it does for the other two. What it CANNOT do is gate the socket on one
    // conversation, because the socket names none — so the principal is captured at the handshake and
    // every event is filtered against it per subscriber (PendingQuestionHub.MayReadAsync) using the
    // same ConversationAuthorizer the REST routes use. Read, not Write: this channel says a question
    // exists and where to answer it; answering still goes through "/ws", which demands Write.
    _ = app.Map(
        "/ws/events",
        async (HttpContext context, PendingQuestionHub hub, ILogger<Program> wsLogger, CancellationToken ct) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket connection required", ct);
                return;
            }

            var principal =
                context.Items[IdentityHttpItems.PrincipalKey] as AchieveAi.LmDotnetTools.LmCore.Identity.Principal;

            var webSocket = await AcceptNegotiatedWebSocketAsync(context);
            var subscriber = await hub.SubscribeAsync(webSocket, principal, ct);
            wsLogger.LogInformation(
                "Event WebSocket connection established ({ConnectionId}).",
                subscriber.ConnectionId
            );

            try
            {
                // Read-only channel. Draining inbound frames is how the socket learns it was closed:
                // without a receive in flight a client close is never observed and the subscriber
                // would be held until the host shuts down.
                var buffer = new byte[1024];
                while (webSocket.State == System.Net.WebSockets.WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var received = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (received.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (System.Net.WebSockets.WebSocketException) { }
            finally
            {
                hub.Unsubscribe(subscriber);
                if (webSocket.State == System.Net.WebSockets.WebSocketState.Open)
                {
                    await webSocket.CloseAsync(
                        System.Net.WebSockets.WebSocketCloseStatus.NormalClosure,
                        "Server closing",
                        CancellationToken.None
                    );
                }

                webSocket.Dispose();
                wsLogger.LogInformation("Event WebSocket connection closed ({ConnectionId}).", subscriber.ConnectionId);
            }
        }
    );

    // Map controllers (conversations, chat-modes, tools, diagnostics)
    _ = app.MapControllers();

    // Fallback for SPA routing.
    // In Development, route through Vite dev server (proxied at /dist/*). The redirect must carry
    // the query string: a deep link like /?threadId=X otherwise lands on /dist/index.html with no
    // query, and the app silently opens the most recent thread instead of the linked one.
    if (app.Environment.IsDevelopment())
    {
        _ = app.MapGet(
            "/",
            (HttpContext context) =>
                Results.Redirect(BuildSpaRedirectTarget(context.Request.QueryString), permanent: false)
        );
    }
    else
    {
        // In non-development environments, serve the built SPA from wwwroot/dist.
        _ = app.MapFallbackToFile("dist/index.html");
    }

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    // Close only the logger this run installed. One process can run this entry point for several hosts in turn (a
    // WebApplicationFactory per test class), and this block runs on the entry point's thread after its own host has
    // stopped, when the next host may already have installed its logger: Log.CloseAndFlush() would dispose that one
    // and leave every logger the next host creates afterwards silent.
    (ownLogger as IDisposable)?.Dispose();
}

public partial class Program
{
    /// <summary>
    /// The sandbox registry's budget for ONE gateway call: its shared client's timeout, which the registry hands
    /// the Sandbox SDK as the transport timeout of every create, version probe and destroy. A cold agent build
    /// makes several such calls; <c>ConversationsController.AgentResolutionBudget</c> bounds a REST turn's wait for
    /// its agent.
    /// </summary>
    internal static readonly TimeSpan SandboxSessionTransportBudget = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The request path with Bug#15's workspace grant replaced by <c>[grant]</c>, for the request log.
    /// Every other path is returned unchanged, character for character.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The grant is a bearer credential: anyone holding it can read that conversation's workspace for the
    /// rest of its lifetime. It lives in a path SEGMENT because a relative reference drops the query
    /// (RFC 3986 section 5.3), which is what makes a rendered page's own <c>img/x.png</c> resolve — so the
    /// credential is unavoidably in the path, and the place to stop it is where the path is written down.
    /// </para>
    /// <para>
    /// Matching is anchored on the whole route shape (<c>/api/conversations/{id}/workspace/{grant}/…</c>),
    /// not on a bare <c>workspace</c> segment, so no other route that happens to contain that word has its
    /// path rewritten. The first match wins and the rest of the path is untouched: nothing after the grant
    /// segment is a credential, and a workspace file's own path is what makes the log line useful at all.
    /// </para>
    /// <para>
    /// This closes the log channel only. The URL still reaches browser history, the address bar of an
    /// "open in new tab", and any reverse proxy or CDN access log in front of this host - all accepted
    /// residual, bounded by the grant's one-hour lifetime. See the note beside
    /// <c>FileBrowserController.ApplyRawHeaders</c>.
    /// </para>
    /// </remarks>
    internal static string RedactWorkspaceGrant(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path ?? string.Empty;
        }

        var segments = path.Split('/');

        // "" / api / conversations / {threadId} / workspace / {grant} / {**path}
        for (var i = 3; i + 1 < segments.Length; i++)
        {
            if (
                string.Equals(segments[i], "workspace", StringComparison.Ordinal)
                && string.Equals(segments[i - 3], "api", StringComparison.Ordinal)
                && string.Equals(segments[i - 2], "conversations", StringComparison.Ordinal)
                && segments[i + 1].Length > 0
            )
            {
                segments[i + 1] = "[grant]";
                return string.Join('/', segments);
            }
        }

        return path;
    }

    /// <summary>
    ///     Every request extra-property key this host's reasoning shapes write: <see cref="BuildReasoningExtraProperties" />
    ///     and <c>CopilotReasoningShaper.Shape</c>. A request moved to another model drops all of them before
    ///     taking that model's own shape, so a key added to either shaper belongs here too.
    /// </summary>
    internal static readonly string[] ReasoningExtraPropertyKeys =
    [
        "Thinking",
        "Reasoning",
        "OutputConfig",
        "reasoning_effort",
    ];

    /// <summary>
    ///     Maps a normalized provider id (plus, for discovered Copilot models, its transport) to the
    ///     reasoning/thinking request options that surface a model's reasoning. Anthropic-format
    ///     providers — the direct <c>anthropic</c>/<c>test-anthropic</c> providers and any Copilot model
    ///     whose transport is <see cref="CopilotModelTransport.Anthropic"/> (the Copilot proxy accepts
    ///     the thinking parameter, verified by
    ///     CopilotAnthropicLiveTests.Thinking_param_is_accepted_by_copilot_backend) — get an extended-
    ///     thinking budget; Copilot models on the OpenAI Responses transport get a reasoning-summary
    ///     request (CopilotResponsesLiveTests confirms gpt-5.5 returns reasoning). Other providers get
    ///     none. Without this wiring, Copilot-backed models return no thinking blocks.
    ///     <para>
    ///     Copilot Claude models that advertise <c>adaptive_thinking</c> (opus 4.x, sonnet 4.6+, sonnet 5)
    ///     REJECT the classic <c>thinking.type.enabled</c> budget request with HTTP 400, and default
    ///     <c>thinking.display</c> to <c>"omitted"</c> — which returns thinking blocks with an empty text
    ///     field and only a signature, so their thinking pills render blank. They get the adaptive shape
    ///     asking for a summarized display instead (#709). Effort is orthogonal, and this helper never
    ///     supplies one: a summarized display returns thinking text with or without
    ///     <c>output_config.effort</c>. An effort reaches the request only when the caller asked for a
    ///     specific one, via <see cref="CopilotReasoningShaper" /> on the paths that shape it.
    ///     </para>
    /// </summary>
    internal static ImmutableDictionary<string, object?> BuildReasoningExtraProperties(
        string normalizedProviderId,
        CopilotModelTransport? copilotTransport = null,
        bool copilotSupportsAdaptiveThinking = false
    )
    {
        var extraProperties = ImmutableDictionary<string, object?>.Empty;
        if (
            string.Equals(normalizedProviderId, "anthropic", StringComparison.Ordinal)
            || string.Equals(normalizedProviderId, "test-anthropic", StringComparison.Ordinal)
            || copilotTransport == CopilotModelTransport.Anthropic
        )
        {
            // Adaptive-thinking Copilot models reject the classic budget request, and stay silent
            // unless the request opts into a summarized display.
            if (copilotSupportsAdaptiveThinking)
            {
                return extraProperties.Add("Thinking", AnthropicThinking.Adaptive());
            }

            var budgetTokens = int.TryParse(
                Environment.GetEnvironmentVariable("ANTHROPIC_THINKING_BUDGET"),
                out var parsed
            )
                ? parsed
                : 2048;
            extraProperties = extraProperties.Add("Thinking", new AnthropicThinking(budgetTokens));
        }
        else if (copilotTransport == CopilotModelTransport.Responses)
        {
            extraProperties = extraProperties.Add("Reasoning", new ResponseReasoningOptions { Summary = "auto" });
        }

        return extraProperties;
    }

    /// <summary>
    /// Builds the root conversation's reasoning metadata from its persisted optional effort. A null request
    /// preserves the host's existing provider-specific reasoning shape. Empty explicitly omits the request.
    /// Recognized non-empty values are capability-shaped for discovered Copilot models. Unknown persisted
    /// values and providers without an advertised effort surface preserve their provider-default shape and
    /// invoke <paramref name="onUnsupportedEffort"/> rather than silently weakening reasoning.
    /// </summary>
    internal static ImmutableDictionary<string, object?> BuildConversationReasoningExtraProperties(
        ProviderRegistry providerRegistry,
        string copilotModelKey,
        string fallbackProviderId,
        string? requestedEffort,
        Action<string>? onUnsupportedEffort = null
    )
    {
        ArgumentNullException.ThrowIfNull(providerRegistry);

        if (requestedEffort is null)
        {
            if (
                !string.IsNullOrWhiteSpace(copilotModelKey)
                && providerRegistry.TryGetCopilotModel(copilotModelKey, out var model)
            )
            {
                return BuildReasoningExtraProperties(
                    fallbackProviderId,
                    model.Transport,
                    model.SupportsAdaptiveThinking
                );
            }

            return BuildReasoningExtraProperties(fallbackProviderId);
        }

        if (requestedEffort.Length == 0)
        {
            // Opting out of an EFFORT request is not opting out of thinking DISPLAY: an adaptive model
            // left at Anthropic's "omitted" default returns empty thinking text either way (#709).
            // Shaping with no effort yields exactly the display opt-in for those models, Empty for the
            // rest — which is what "explicitly omits the request" has always meant here.
            return
                !string.IsNullOrWhiteSpace(copilotModelKey)
                && providerRegistry.TryGetCopilotModel(copilotModelKey, out var effortlessModel)
                ? CopilotReasoningShaper.Shape(effortlessModel, requestedEffort: null)
                : ImmutableDictionary<string, object?>.Empty;
        }

        if (!ConversationRootReasoningEffort.TryParse(requestedEffort, out var parsedEffort))
        {
            onUnsupportedEffort?.Invoke(requestedEffort);
            return BuildConversationReasoningExtraProperties(
                providerRegistry,
                copilotModelKey,
                fallbackProviderId,
                requestedEffort: null
            );
        }

        if (!string.IsNullOrWhiteSpace(copilotModelKey) && providerRegistry.TryGetCopilotModel(copilotModelKey, out _))
        {
            return BuildControllerReasoningExtraProperties(
                providerRegistry,
                copilotModelKey,
                fallbackProviderId,
                parsedEffort
            );
        }

        onUnsupportedEffort?.Invoke(requestedEffort);
        return BuildReasoningExtraProperties(fallbackProviderId);
    }

    /// <summary>
    /// Reports the exact provider capability-shaped effort represented by root reasoning metadata.
    /// The result is a safe configuration token, not reasoning content.
    /// </summary>
    internal static string? ReadShapedReasoningEffort(ImmutableDictionary<string, object?> extraProperties) =>
        extraProperties.TryGetValue("Reasoning", out var reasoning)
        && reasoning is ResponseReasoningOptions { Effort: { } responsesEffort }
            ? responsesEffort
        : extraProperties.TryGetValue("OutputConfig", out var outputConfig)
        && outputConfig is AnthropicOutputConfig { Effort: { } anthropicEffort }
            ? anthropicEffort
        : null;

    /// <summary>
    ///     Builds the reasoning metadata for a StartWorkflowAgent CONTROLLER loop (and its plain-path
    ///     delegates), shaped for the controller's own model so the orchestrator thinks at the parent's
    ///     level instead of running un-nudged (the observed "acts as dumb as it acts" starvation). The
    ///     controller inherits a fixed <paramref name="effort"/> floor (Option A: High when the parent can
    ///     think) rather than a copied dictionary, because the controller may run on a per-run preferred
    ///     model whose transport differs from the conversation's.
    ///     <para>
    ///     Resolution mirrors <see cref="BuildReasoningExtraProperties"/> but keyed off the CONTROLLER model:
    ///     an adaptive Copilot Claude model reasons via <c>output_config.effort</c> and returns readable
    ///     thinking only with the summarized display opt-in — Shape emits both; a classic Copilot Claude
    ///     model advertises no efforts, so Shape is empty and we fall back to the classic thinking budget
    ///     for its transport; a non-Copilot controller model uses the provider-id mapping. Returns
    ///     <see cref="ImmutableDictionary{TKey,TValue}.Empty"/> only when the resolved model/provider
    ///     genuinely carries no reasoning surface.
    ///     </para>
    /// </summary>
    internal static ImmutableDictionary<string, object?> BuildControllerReasoningExtraProperties(
        ProviderRegistry providerRegistry,
        string copilotModelKey,
        string fallbackProviderId,
        ReasoningEffort effort = ReasoningEffort.High
    )
    {
        ArgumentNullException.ThrowIfNull(providerRegistry);

        if (
            !string.IsNullOrWhiteSpace(copilotModelKey)
            && providerRegistry.TryGetCopilotModel(copilotModelKey, out var copilotModel)
        )
        {
            var shaped = CopilotReasoningShaper.Shape(copilotModel, effort);
            if (shaped.Count > 0)
            {
                return shaped;
            }

            // Classic Copilot Claude advertises no efforts (Shape empty); fall back to the classic
            // thinking budget shaped for its transport. An adaptive model never reaches here — Shape
            // always returns at least its display opt-in — so this is the classic path only.
            return BuildReasoningExtraProperties(
                fallbackProviderId,
                copilotModel.Transport,
                copilotModel.SupportsAdaptiveThinking
            );
        }

        return BuildReasoningExtraProperties(fallbackProviderId);
    }

    private static IStreamingAgent CreateTestAgent(
        ILoggerFactory loggerFactory,
        ITestAgentBuilder testAgentBuilder,
        RetryOptions retryOptions
    )
    {
        var testHandler = testAgentBuilder.CreateHandler("test", loggerFactory);

        var httpClient = new HttpClient(testHandler) { BaseAddress = new Uri("http://test-mode/v1") };

        var openClient = new OpenClient(
            httpClient,
            "http://test-mode/v1",
            logger: loggerFactory.CreateLogger<OpenClient>(),
            retryOptions: retryOptions
        );

        return new OpenClientAgent("MockLLM", openClient, loggerFactory.CreateLogger<OpenClientAgent>());
    }

    /// <summary>
    ///     Creates an OpenAI-compatible agent (works with OpenAI, Kimi 2.5 OpenAI mode, etc.).
    ///     Reads OPENAI_API_KEY, OPENAI_BASE_URL from env vars.
    /// </summary>
    private static IStreamingAgent CreateOpenAiAgent(ILoggerFactory loggerFactory, RetryOptions retryOptions)
    {
        var apiKey = EnvironmentHelper.GetApiKeyFromEnv("OPENAI_API_KEY");
        var baseUrl = EnvironmentHelper.GetApiBaseUrlFromEnv(
            "OPENAI_BASE_URL",
            defaultValue: "https://api.openai.com/v1"
        );

        Log.Information("Creating OpenAI agent with base URL: {BaseUrl}", baseUrl);

        var openClient = new OpenClient(
            apiKey,
            baseUrl,
            logger: loggerFactory.CreateLogger<OpenClient>(),
            retryOptions: retryOptions
        );

        return new OpenClientAgent("OpenAI", openClient, loggerFactory.CreateLogger<OpenClientAgent>());
    }

    /// <summary>
    ///     Creates an Anthropic-compatible agent (works with Anthropic, Kimi 2.5 Anthropic mode, etc.).
    ///     Reads ANTHROPIC_API_KEY, ANTHROPIC_BASE_URL from env vars.
    /// </summary>
    private static IStreamingAgent CreateAnthropicAgent(ILoggerFactory loggerFactory, RetryOptions retryOptions)
    {
        var apiKey = EnvironmentHelper.GetApiKeyFromEnv("ANTHROPIC_API_KEY");
        var baseUrl = EnvironmentHelper.GetApiBaseUrlFromEnv(
            "ANTHROPIC_BASE_URL",
            defaultValue: "https://api.anthropic.com/v1"
        );

        Log.Information("Creating Anthropic agent with base URL: {BaseUrl}", baseUrl);

        var anthropicClient = new AnthropicClient(
            apiKey,
            baseUrl: baseUrl,
            logger: loggerFactory.CreateLogger<AnthropicClient>(),
            retryOptions: retryOptions
        );

        return new AnthropicAgent("Anthropic", anthropicClient, loggerFactory.CreateLogger<AnthropicAgent>());
    }

    /// <summary>
    ///     Creates an agent for a discovered Anthropic-compatible provider-family model (e.g. DeepSeek),
    ///     using that model's own base URL/API key rather than fixed env vars — see
    ///     <see cref="AnthropicCompatProviders.DiscoverFromEnv"/>.
    /// </summary>
    private static IStreamingAgent CreateAnthropicCompatAgent(
        AnthropicCompatModel model,
        ILoggerFactory loggerFactory,
        RetryOptions retryOptions
    )
    {
        // BaseUrl is operator-controlled (the family's {KEY}_ANTHROPIC_URL env var) and could carry
        // credentials in its user-info (user:pass@host) or query (?token=...) components. Log ONLY the
        // validated scheme+host+port origin so no secret material is persisted to application logs.
        var baseUrlOrigin = Uri.TryCreate(model.BaseUrl, UriKind.Absolute, out var parsedBaseUrl)
            ? $"{parsedBaseUrl.Scheme}://{parsedBaseUrl.Host}:{parsedBaseUrl.Port}"
            : "(invalid base URL)";
        Log.Information(
            "Creating {FamilyKey} agent with base URL origin: {BaseUrlOrigin}",
            model.FamilyKey,
            baseUrlOrigin
        );

        var anthropicClient = new AnthropicClient(
            model.ApiKey,
            baseUrl: model.BaseUrl,
            logger: loggerFactory.CreateLogger<AnthropicClient>(),
            retryOptions: retryOptions
        );

        return new AnthropicAgent(model.FamilyKey, anthropicClient, loggerFactory.CreateLogger<AnthropicAgent>());
    }

    // Shared across the GitHub Copilot-backed agents: one token (resolved from the Copilot/gh CLI
    // login) and one client-session id for the process lifetime.
    private static readonly Lazy<ICopilotTokenProvider> s_copilotTokenProvider = new(() =>
        new CliCredentialCopilotTokenProvider()
    );

    private static readonly Lazy<CopilotSessionContext> s_copilotSession = new(() => new CopilotSessionContext());

    /// <summary>
    ///     Discovers the routable Anthropic/OpenAI GitHub Copilot models. Returns an empty list when no
    ///     Copilot token resolves or the <c>/models</c> call fails/times out, so the sample degrades to
    ///     exposing no Copilot models rather than failing. Runs synchronously — it is called from the
    ///     <see cref="ProviderRegistry"/> DI factory (which resolves lazily on the first
    ///     <c>GET /api/providers</c>); ASP.NET Core has no <c>SynchronizationContext</c> so the blocking
    ///     wait cannot deadlock. A short discovery timeout bounds first-request latency if the Copilot
    ///     host hangs, instead of blocking the request thread for the HttpClient default timeout.
    /// </summary>
    private static IReadOnlyList<CopilotModelInfo> DiscoverCopilotModels(ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("LmStreaming.Sample.CopilotModelDiscovery");

        // Gate on a resolvable Copilot token first (same sync check ProviderRegistry uses for its
        // availability flag) so we don't fire an unauthenticated /models request when the developer
        // isn't logged in.
        if (new CliCredentialCopilotTokenProvider().ResolveToken() is null)
        {
            logger.LogInformation("No GitHub Copilot token resolved; skipping Copilot model discovery.");
            return [];
        }

        var client = new CopilotModelsClient(s_copilotTokenProvider.Value, s_copilotSession.Value, logger: logger);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return client.GetModelsAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // The bounded discovery timeout elapsed — degrade to no Copilot models rather than
            // blocking startup. (The client propagates genuine cancellation; the sample owns the
            // timeout-to-empty fallback.)
            logger.LogWarning("Copilot model discovery timed out; exposing no Copilot models.");
            return [];
        }
    }

    /// <summary>
    ///     Builds the agent for a discovered Copilot model. Registered as a service only so a test can
    ///     replace it; the default is <see cref="CreateCopilotModelAgent"/>.
    /// </summary>
    internal delegate IStreamingAgent CopilotModelAgentFactory(
        CopilotModelInfo model,
        ILoggerFactory loggerFactory,
        RetryOptions? retryOptions,
        bool replayReasoning
    );

    /// <summary>
    ///     Maps a discovered Copilot model's transport to the matching agent factory. Anthropic-shaped
    ///     models route through the Copilot Messages backend; OpenAI-shaped models (and Grok) through the
    ///     Copilot Responses backend; Chat-Completions-only models (Gemini) through Copilot's
    ///     <c>/chat/completions</c>.
    /// </summary>
    internal static IStreamingAgent CreateCopilotModelAgent(
        CopilotModelInfo model,
        ILoggerFactory loggerFactory,
        RetryOptions? retryOptions = null,
        bool replayReasoning = false
    )
    {
        return model.Transport switch
        {
            CopilotModelTransport.Anthropic => CreateCopilotAnthropicAgent(
                model.DisplayName,
                loggerFactory,
                retryOptions
            ),
            CopilotModelTransport.Responses => CreateCopilotResponsesAgent(
                model.DisplayName,
                loggerFactory,
                retryOptions,
                replayReasoning
            ),
            CopilotModelTransport.ChatCompletions => CreateCopilotChatCompletionsAgent(
                model.DisplayName,
                loggerFactory,
                retryOptions
            ),
            _ => throw new ProviderUnavailableException(model.Id, $"unsupported Copilot transport {model.Transport}"),
        };
    }

    /// <summary>
    ///     Creates an Anthropic Messages agent (Sonnet/Haiku) routed through the GitHub Copilot
    ///     backend. The model id is supplied per-thread by <see cref="GetModelIdForProvider"/>.
    /// </summary>
    private static IStreamingAgent CreateCopilotAnthropicAgent(
        string name,
        ILoggerFactory loggerFactory,
        RetryOptions? retryOptions
    )
    {
        Log.Information("Creating Copilot-backed Anthropic agent: {Name}", name);
        return CopilotAnthropicAgentFactory.Create(
            name,
            s_copilotTokenProvider.Value,
            timeout: CopilotResponseTimeout,
            session: s_copilotSession.Value,
            logger: loggerFactory.CreateLogger<AnthropicAgent>(),
            retryOptions: retryOptions
        );
    }

    /// <summary>
    ///     Time-to-first-response ceiling for Copilot-backed streaming agents. Because the streaming
    ///     clients read with <c>ResponseHeadersRead</c>, this bounds how long a stuck/dead upstream
    ///     connection blocks before it surfaces as a timeout — it does NOT cap a healthy stream's length.
    ///     A tight-but-generous default (120s) keeps a hung backend from freezing a whole run (including a
    ///     blocking sub-agent spawn) for the full 5-minute HTTP default. Override with
    ///     <c>COPILOT_RESPONSE_TIMEOUT_SECONDS</c>.
    /// </summary>
    private static TimeSpan CopilotResponseTimeout =>
        int.TryParse(Environment.GetEnvironmentVariable("COPILOT_RESPONSE_TIMEOUT_SECONDS"), out var seconds)
        && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(120);

    /// <summary>
    ///     Creates an OpenAI Responses agent (GPT-5.5 / GPT-5.5 mini) routed through the GitHub Copilot
    ///     backend over SSE (stateless per turn — the multi-turn loop resends full history each turn).
    /// </summary>
    private static IStreamingAgent CreateCopilotResponsesAgent(
        string name,
        ILoggerFactory loggerFactory,
        RetryOptions? retryOptions,
        bool replayReasoning
    )
    {
        Log.Information("Creating Copilot-backed OpenAI Responses agent: {Name}", name);
        return CopilotResponsesAgentFactory.Create(
            name,
            s_copilotTokenProvider.Value,
            CopilotResponsesTransport.Sse,
            s_copilotSession.Value,
            logger: loggerFactory.CreateLogger<OpenAiResponsesAgent>(),
            retryOptions: retryOptions,
            replayReasoning: replayReasoning
        );
    }

    /// <summary>
    ///     Creates an OpenAI Chat Completions agent (Gemini) routed through the GitHub Copilot backend.
    /// </summary>
    private static IStreamingAgent CreateCopilotChatCompletionsAgent(
        string name,
        ILoggerFactory loggerFactory,
        RetryOptions? retryOptions
    )
    {
        Log.Information("Creating Copilot-backed Chat Completions agent: {Name}", name);
        return CopilotChatCompletionsAgentFactory.Create(
            name,
            s_copilotTokenProvider.Value,
            timeout: CopilotResponseTimeout,
            session: s_copilotSession.Value,
            logger: loggerFactory.CreateLogger<OpenClientAgent>(),
            retryOptions: retryOptions
        );
    }

    /// <summary>
    ///     Gets the model ID based on the provider mode and env vars.
    /// </summary>
    /// <summary>
    ///     Creates an Anthropic-format test agent using an <see cref="ITestAgentBuilder"/>-supplied handler.
    ///     This supports server-side tools (web_search, web_fetch, code_execution) and citations.
    /// </summary>
    private static IStreamingAgent CreateAnthropicTestAgent(
        ILoggerFactory loggerFactory,
        ITestAgentBuilder testAgentBuilder,
        RetryOptions retryOptions
    )
    {
        var testHandler = testAgentBuilder.CreateHandler("test-anthropic", loggerFactory);

        var httpClient = new HttpClient(testHandler) { BaseAddress = new Uri("http://test-mode/v1") };

        var anthropicClient = new AnthropicClient(
            httpClient,
            baseUrl: "http://test-mode/v1",
            logger: loggerFactory.CreateLogger<AnthropicClient>(),
            retryOptions: retryOptions
        );

        return new AnthropicAgent("MockAnthropic", anthropicClient, loggerFactory.CreateLogger<AnthropicAgent>());
    }

    /// <summary>
    ///     The system prompt a CLI-provider agent actually runs with: the mode prompt this factory was
    ///     handed — already carrying the workspace suffix and discovered CLAUDE.md/AGENTS.md block on the
    ///     sandbox path, which passes the rebuilt <c>effectiveMode</c>, and the bare mode prompt
    ///     elsewhere — plus the caller's provisioned appendix appended LAST. Same composition the generic
    ///     <c>MultiTurnAgentLoop</c> path performs inline.
    ///     <para>
    ///     Applied in EVERY CLI provider factory, not just the one an S2S caller happens to use today.
    ///     The provider is one config line (<c>LmStreamingProviderId</c>), and the appendix is the ONLY
    ///     channel a headless caller has for its methodology and output contract (#528) — a factory that
    ///     silently drops it turns a config edit into a silent regression, and the
    ///     <c>AppendixChars</c> composition log that exists to catch that recurrence would be blind on
    ///     exactly the path that regressed.
    ///     </para>
    ///     <para>
    ///     Sync-over-async by necessity: the agent-factory delegate these run under is synchronous, so
    ///     this follows the <c>GetAwaiter().GetResult()</c> pattern already used throughout it rather
    ///     than introducing a second seam.
    ///     </para>
    /// </summary>
    private static string ComposeCliProviderSystemPrompt(
        IConversationStore conversationStore,
        string threadId,
        string? modeSystemPrompt,
        ILoggerFactory loggerFactory
    ) =>
        SystemPromptAugmenter
            .ComposeAsync(
                conversationStore,
                threadId,
                modeSystemPrompt,
                logger: loggerFactory.CreateLogger("LmStreaming.Sample.SystemPromptCompose")
            )
            .GetAwaiter()
            .GetResult();

    private static CodexAgentLoop CreateCodexAgentLoop(
        string threadId,
        AgentProfile mode,
        FunctionRegistry functionRegistry,
        string? requestResponseDumpFileName,
        IConversationStore conversationStore,
        ILoggerFactory loggerFactory,
        string mcpEndpointUrl,
        string? llmQueryMcpBaseUrl,
        string? llmQueryMcpExamType,
        string? mockBaseUrlOverride = null,
        string? mockApiKeyOverride = null,
        MultiTurnLifecycleServices? lifecycleServices = null
    )
    {
        var enabledTools = mode.EnabledTools;
        var codexOptions = CreateCodexOptions(requestResponseDumpFileName, threadId);
        if (!string.IsNullOrWhiteSpace(mockBaseUrlOverride))
        {
            codexOptions = codexOptions with
            {
                BaseUrl = mockBaseUrlOverride,
                ApiKey = mockApiKeyOverride ?? codexOptions.ApiKey,
            };
        }
        if (enabledTools is { Count: > 0 } && !enabledTools.Contains("web_search", StringComparer.OrdinalIgnoreCase))
        {
            codexOptions = codexOptions with { WebSearchMode = "disabled" };
        }

        var mcpServers = new Dictionary<string, CodexMcpServerConfig>
        {
            ["sample_tools"] = new CodexMcpServerConfig
            {
                Url = mcpEndpointUrl,
                Enabled = true,
                EnabledTools = enabledTools == null ? null : [.. enabledTools],
            },
        };

        // Add LlmQuery book search MCP server if configured (medical knowledge mode)
        if (!string.IsNullOrEmpty(llmQueryMcpBaseUrl))
        {
            var queryParams = BuildLlmQueryParams(threadId, llmQueryMcpExamType ?? "NeetPG");
            mcpServers["books"] = new CodexMcpServerConfig
            {
                Url = $"{llmQueryMcpBaseUrl}/mcp/query?{queryParams}",
                Enabled = true,
            };
        }

        return new CodexAgentLoop(
            codexOptions,
            mcpServers,
            functionRegistry,
            enabledTools,
            threadId,
            systemPrompt: ComposeCliProviderSystemPrompt(conversationStore, threadId, mode.SystemPrompt, loggerFactory),
            defaultOptions: new GenerateReplyOptions
            {
                ModelId = GetModelIdForProvider("codex"),
                RequestResponseDumpFileName = requestResponseDumpFileName,
                PromptCaching = PromptCachingMode.Auto,
            },
            store: conversationStore,
            logger: loggerFactory.CreateLogger<CodexAgentLoop>(),
            loggerFactory: loggerFactory,
            persistRunLedger: true,
            lifecycleServices: lifecycleServices
        );
    }

    private static CodexSdkOptions CreateCodexOptions(string? requestResponseDumpFileName, string threadId)
    {
        var codexCliPath = ResolveCodexCliPath(Environment.GetEnvironmentVariable("CODEX_CLI_PATH"));
        var codexCliMinVersion = Environment.GetEnvironmentVariable("CODEX_CLI_MIN_VERSION") ?? "0.101.0";
        var apiKey = Environment.GetEnvironmentVariable("CODEX_API_KEY");
        var webSearchMode = Environment.GetEnvironmentVariable("CODEX_WEB_SEARCH_MODE") ?? "disabled";
        var sandboxMode = Environment.GetEnvironmentVariable("CODEX_SANDBOX_MODE") ?? "workspace-write";
        var approvalPolicy = Environment.GetEnvironmentVariable("CODEX_APPROVAL_POLICY") ?? "on-request";
        var baseUrl = Environment.GetEnvironmentVariable("CODEX_BASE_URL");
        var model = Environment.GetEnvironmentVariable("CODEX_MODEL") ?? "gpt-5.3-codex";
        var baseInstructions = Environment.GetEnvironmentVariable("CODEX_BASE_INSTRUCTIONS");
        var developerInstructions = Environment.GetEnvironmentVariable("CODEX_DEVELOPER_INSTRUCTIONS");
        var modelInstructionsFile = Environment.GetEnvironmentVariable("CODEX_MODEL_INSTRUCTIONS_FILE");
        var toolBridgeModeRaw = Environment.GetEnvironmentVariable("CODEX_TOOL_BRIDGE_MODE") ?? "hybrid";
        var exposeInternalToolsAsToolMessages =
            !bool.TryParse(
                Environment.GetEnvironmentVariable("CODEX_EXPOSE_INTERNAL_TOOLS_AS_TOOL_MESSAGES"),
                out var parsedExposeInternalToolsAsToolMessages
            ) || parsedExposeInternalToolsAsToolMessages;
        var emitLegacyInternalToolReasoningSummaries =
            bool.TryParse(
                Environment.GetEnvironmentVariable("CODEX_EMIT_LEGACY_INTERNAL_TOOL_REASONING_SUMMARIES"),
                out var parsedEmitLegacyInternalToolReasoningSummaries
            ) && parsedEmitLegacyInternalToolReasoningSummaries;
        var networkEnabled =
            !bool.TryParse(
                Environment.GetEnvironmentVariable("CODEX_NETWORK_ACCESS_ENABLED"),
                out var parsedNetworkEnabled
            ) || parsedNetworkEnabled;
        var skipGitRepoCheck =
            !bool.TryParse(Environment.GetEnvironmentVariable("CODEX_SKIP_GIT_REPO_CHECK"), out var parsedSkipGit)
            || parsedSkipGit;
        var emitSyntheticUpdates =
            bool.TryParse(
                Environment.GetEnvironmentVariable("CODEX_EMIT_SYNTHETIC_MESSAGE_UPDATES"),
                out var parsedEmitSyntheticUpdates
            ) && parsedEmitSyntheticUpdates;
        // Retained as a diagnostic-only compatibility knob; raw provider streaming remains default.
        var syntheticChunkSize = int.TryParse(
            Environment.GetEnvironmentVariable("CODEX_SYNTHETIC_MESSAGE_UPDATE_CHUNK_CHARS"),
            out var parsedChunkSize
        )
            ? parsedChunkSize
            : 28;
        var modelInstructionsThresholdChars = int.TryParse(
            Environment.GetEnvironmentVariable("CODEX_MODEL_INSTRUCTIONS_THRESHOLD_CHARS"),
            out var parsedModelInstructionsThresholdChars
        )
            ? parsedModelInstructionsThresholdChars
            : 8000;
        var appServerStartupTimeoutMs = int.TryParse(
            Environment.GetEnvironmentVariable("CODEX_APP_SERVER_STARTUP_TIMEOUT_MS"),
            out var parsedAppServerStartupTimeoutMs
        )
            ? parsedAppServerStartupTimeoutMs
            : 30000;
        var turnCompletionTimeoutMs = int.TryParse(
            Environment.GetEnvironmentVariable("CODEX_TURN_COMPLETION_TIMEOUT_MS"),
            out var parsedTurnCompletionTimeoutMs
        )
            ? parsedTurnCompletionTimeoutMs
            : 120000;
        var turnInterruptGracePeriodMs = int.TryParse(
            Environment.GetEnvironmentVariable("CODEX_TURN_INTERRUPT_GRACE_PERIOD_MS"),
            out var parsedTurnInterruptGracePeriodMs
        )
            ? parsedTurnInterruptGracePeriodMs
            : 5000;
        var rpcTraceEnabledFromEnv =
            bool.TryParse(Environment.GetEnvironmentVariable("CODEX_RPC_TRACE_ENABLED"), out var parsedRpcTraceEnabled)
            && parsedRpcTraceEnabled;
        var rpcTraceFileFromEnv = Environment.GetEnvironmentVariable("CODEX_RPC_TRACE_FILE");

        var toolBridgeMode = Enum.TryParse<CodexToolBridgeMode>(
            toolBridgeModeRaw,
            ignoreCase: true,
            out var parsedToolBridgeMode
        )
            ? parsedToolBridgeMode
            : CodexToolBridgeMode.Hybrid;

        var sessionId = !string.IsNullOrWhiteSpace(requestResponseDumpFileName)
            ? Path.GetFileName(requestResponseDumpFileName)
            : $"{threadId}-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfff}";
        var traceFilePath =
            !string.IsNullOrWhiteSpace(requestResponseDumpFileName) ? $"{requestResponseDumpFileName}.codex.rpc.jsonl"
            : string.IsNullOrWhiteSpace(rpcTraceFileFromEnv) ? null
            : rpcTraceFileFromEnv;
        var enableRpcTrace = rpcTraceEnabledFromEnv || !string.IsNullOrWhiteSpace(requestResponseDumpFileName);
        if (enableRpcTrace && string.IsNullOrWhiteSpace(traceFilePath))
        {
            var logsDir = Path.Combine(AppContext.BaseDirectory, "logs");
            _ = Directory.CreateDirectory(logsDir);
            traceFilePath = Path.Combine(logsDir, $"codex-rpc-{sessionId}.jsonl");
        }

        return new CodexSdkOptions
        {
            CodexCliPath = codexCliPath,
            CodexCliMinVersion = codexCliMinVersion,
            AppServerStartupTimeoutMs = appServerStartupTimeoutMs,
            TurnCompletionTimeoutMs = turnCompletionTimeoutMs,
            TurnInterruptGracePeriodMs = turnInterruptGracePeriodMs,
            Model = model,
            ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl,
            WebSearchMode = webSearchMode,
            SandboxMode = sandboxMode,
            ApprovalPolicy = approvalPolicy,
            NetworkAccessEnabled = networkEnabled,
            SkipGitRepoCheck = skipGitRepoCheck,
            BaseInstructions = string.IsNullOrWhiteSpace(baseInstructions) ? null : baseInstructions,
            DeveloperInstructions = string.IsNullOrWhiteSpace(developerInstructions) ? null : developerInstructions,
            ModelInstructionsFile = string.IsNullOrWhiteSpace(modelInstructionsFile) ? null : modelInstructionsFile,
            UseModelInstructionsFileThresholdChars = modelInstructionsThresholdChars,
            ToolBridgeMode = toolBridgeMode,
            ExposeCodexInternalToolsAsToolMessages = exposeInternalToolsAsToolMessages,
            EmitLegacyInternalToolReasoningSummaries = emitLegacyInternalToolReasoningSummaries,
            EmitSyntheticMessageUpdates = emitSyntheticUpdates,
            SyntheticMessageUpdateChunkChars = syntheticChunkSize,
            EnableRpcTrace = enableRpcTrace,
            RpcTraceFilePath = traceFilePath,
#pragma warning disable CS0618 // Trace-only label; explicitly forwarded for RPC dump correlation.
            CodexSessionId = sessionId,
#pragma warning restore CS0618
            ProviderMode = "codex",
            Provider = "codex",
        };
    }

    private static string ResolveCodexCliPath(string? configuredPath)
    {
        return ResolveCodexCliPath(
            configuredPath,
            OperatingSystem.IsWindows(),
            Environment.GetEnvironmentVariable("PATH")
        );
    }

    private static string ResolveCodexCliPath(string? configuredPath, bool isWindows, string? path)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath;
        }

        if (!isWindows)
        {
            return "codex";
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return "codex";
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var executableName in new[] { "codex.exe", "codex.cmd" })
            {
                var candidate = Path.Combine(directory, executableName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return "codex";
    }

    private static string GetModelIdForProvider(string providerMode)
    {
        return providerMode.ToLowerInvariant() switch
        {
            "openai" => Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-4o",
            "anthropic" => Environment.GetEnvironmentVariable("ANTHROPIC_MODEL") ?? "claude-sonnet-4-20250514",
            "test-anthropic" => "claude-sonnet-4-5-20250929",
            "claude" or "claude-mock" => Environment.GetEnvironmentVariable("CLAUDE_MODEL") ?? "claude-sonnet-4-6",
            "codex" or "codex-mock" => Environment.GetEnvironmentVariable("CODEX_MODEL") ?? "gpt-5.3-codex",
            "copilot" or "copilot-mock" => Environment.GetEnvironmentVariable("COPILOT_MODEL") ?? "claude-sonnet-4.5",
            _ => "test-model",
        };
    }

    /// <summary>
    ///     Gets the built-in (server-side) tools based on the provider mode.
    ///     These are tools that execute on the provider's servers (e.g., Anthropic web_search).
    ///     Enabled for the providers backed by the real Anthropic Messages API — the live
    ///     <c>anthropic</c> provider and the <c>test-anthropic</c> mock.
    ///     NOT enabled for the Copilot-backed Claude models (<c>sonnet</c> / <c>haiku</c>): even
    ///     though they speak the Anthropic Messages format, the GitHub Copilot backend rejects the
    ///     server-side web_search tool with HTTP 400
    ///     (<c>{"error":{"message":"The use of the web search tool is not supported.","code":"unsupported_value"}}</c>),
    ///     which would break every request. Re-enable here if/when Copilot adds support.
    /// </summary>
    private static List<object>? GetBuiltInToolsForProvider(string providerMode)
    {
        return providerMode.ToLowerInvariant() switch
        {
            "anthropic" or "test-anthropic" => [new AnthropicWebSearchTool()],
            _ => null,
        };
    }

    /// <summary>
    ///     The model id a provider id runs: a discovered Copilot model's raw id and a discovered
    ///     Anthropic-compatible model's configured name, both verbatim; a fixed provider's curated id otherwise.
    /// </summary>
    internal static string ResolveModelIdForProvider(ProviderRegistry registry, string providerId) =>
        registry.TryGetCopilotModel(providerId, out var copilotModel) ? copilotModel.Id
        : registry.TryGetAnthropicCompatModel(providerId, out var compatModel) ? compatModel.ModelName
        : GetModelIdForProvider(providerId);

    internal static IReadOnlyList<string> GetModelFallbackSourcesWithAvailableTargets(
        IConfiguration configuration,
        ProviderRegistry registry
    )
    {
        var result = new List<string>();
        foreach (var source in configuration.GetSection("LmStreaming:ModelFallback").GetChildren())
        {
            var sourceId = source.Key.Trim().ToLowerInvariant();
            if (sourceId.Length == 0)
            {
                continue;
            }

            var fallbackIds = ReadConfiguredModelFallbackProviderIds(configuration, sourceId);
            if (
                fallbackIds.Any(targetId =>
                {
                    if (!registry.IsAvailable(targetId))
                    {
                        return false;
                    }

                    try
                    {
                        return !string.IsNullOrWhiteSpace(ResolveModelIdForProvider(registry, targetId));
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                })
            )
            {
                result.Add(sourceId);
            }
        }

        return result;
    }

    private static string[] ReadConfiguredModelFallbackProviderIds(IConfiguration configuration, string sourceId)
    {
        var section = configuration.GetSection($"LmStreaming:ModelFallback:{sourceId}");
        // Blank, not null, is how a list's parent key reads when the setting comes through host settings.
        string[]? fallbackIds = string.IsNullOrWhiteSpace(section.Value) ? section.Get<string[]>() : [section.Value];
        return fallbackIds is not { Length: > 0 }
            ? []
            :
            [
                .. fallbackIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim().ToLowerInvariant())
                    .Where(id => id != sourceId)
                    .Distinct(StringComparer.OrdinalIgnoreCase),
            ];
    }

    /// <summary>
    ///     Opt-in model fallback for a conversation's provider (#930 P1 item 8). The array
    ///     <c>LmStreaming:ModelFallback:{providerId}</c> lists provider ids to try, in order, when this one is
    ///     down; no entry returns <paramref name="primary" /> unchanged.
    ///     <see cref="ModelFallbackMiddleware.IsProviderOutage" /> decides which failures fall back.
    /// </summary>
    /// <remarks>
    ///     Each fallback runs its own model id, gets the built-in tools its own provider offers that the mode
    ///     allows (<paramref name="modeBuiltInAllowList" />, the same filter the primary's built-ins went
    ///     through), and gets its provider's default reasoning shape: a provisioned root reasoning effort is
    ///     not carried over. A single provider id written as a plain string is a one-entry list. A fallback
    ///     provider that is not available (no key or login) or cannot be built is skipped with a warning rather
    ///     than failing the conversation, which never needed it to start: left in the chain, its 401 would end
    ///     the chain before a later target that works. A target with native search drops the function web
    ///     tools; any other target gets <paramref name="webTools" /> in its own request, so a mode that lists
    ///     web search keeps it after a hop. If such a target could not search (no <c>JINA_API_KEY</c>), it is
    ///     skipped with a warning, because an answer that silently lost its search can read as sourced. A
    ///     mode with no tool list promises no search, so that target still answers, with a warning. Copilot's
    ///     hosted search never counts here, because the outage behind a hop takes it down too.
    /// </remarks>
    internal static IStreamingAgent WithConfiguredModelFallback(
        IServiceProvider sp,
        string providerId,
        IStreamingAgent primary,
        Func<string, IStreamingAgent> agentFactory,
        IReadOnlyList<string>? modeBuiltInAllowList,
        FallbackWebTools webTools
    )
    {
        var configuration = sp.GetRequiredService<IConfiguration>();
        var normalizedProviderId = providerId.Trim().ToLowerInvariant();
        var fallbackIds = ReadConfiguredModelFallbackProviderIds(configuration, normalizedProviderId);
        if (fallbackIds.Length == 0)
        {
            return primary;
        }

        var registry = sp.GetRequiredService<ProviderRegistry>();
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("LmStreaming.Sample.ModelFallback");
        var targets = new List<FallbackTarget>();
        foreach (var targetId in fallbackIds)
        {
            if (!registry.IsAvailable(targetId))
            {
                logger.LogWarning(
                    "Model fallback target {ToProvider} for {FromProvider} is unavailable and is skipped",
                    targetId,
                    providerId
                );
                continue;
            }

            var targetBuiltIns = ModeToolFilter.FilterBuiltInTools(
                GetBuiltInToolsForProvider(targetId),
                modeBuiltInAllowList
            );
            var hasNativeSearch = targetBuiltIns is { Count: > 0 };
            if (!hasNativeSearch && webTools.ModeEnablesSearch && !webTools.CanSearch)
            {
                if (webTools.SearchRequired)
                {
                    logger.LogWarning(
                        "Model fallback target {ToProvider} for {FromProvider} has no web search (JINA_API_KEY is not set or web tools are not configured) and is skipped",
                        targetId,
                        providerId
                    );
                    continue;
                }

                logger.LogWarning(
                    "Model fallback target {ToProvider} for {FromProvider} will answer without web search (JINA_API_KEY is not set or web tools are not configured)",
                    targetId,
                    providerId
                );
            }

            IStreamingAgent targetAgent;
            try
            {
                targetAgent = agentFactory(targetId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Model fallback target {ToProvider} for {FromProvider} is unavailable and is skipped",
                    targetId,
                    providerId
                );
                continue;
            }

            IReadOnlyList<FunctionContract> hiddenWebTools = hasNativeSearch ? [] : webTools.RegisterHidden();
            var targetReasoning = BuildConversationReasoningExtraProperties(
                registry,
                targetId,
                targetId,
                requestedEffort: null
            );
            var targetModelId = ResolveModelIdForProvider(registry, targetId);
            var targetCaching = PromptCacheSettings.ModeForModel(configuration, targetModelId);
            targets.Add(
                new FallbackTarget(
                    targetModelId,
                    targetAgent,
                    options =>
                        options with
                        {
                            // The 1-hour setting is per model, so a hop follows the target's own.
                            PromptCaching =
                                options.PromptCaching == PromptCachingMode.Off ? PromptCachingMode.Off : targetCaching,
                            BuiltInTools = targetBuiltIns,
                            Functions = webTools.ShapeFunctions(options.Functions, hasNativeSearch, hiddenWebTools),
                            ExtraProperties = options
                                .ExtraProperties.RemoveRange(ReasoningExtraPropertyKeys)
                                .SetItems(targetReasoning),
                        }
                )
            );
        }

        return targets.Count == 0 ? primary : new ModelFallbackAgent(primary, targets, logger);
    }

    /// <summary>
    ///     The stable key this host publishes a conversation's <see cref="WorkflowManager"/> under, so a
    ///     later mode/model switch can take over the SAME manager — and with it the workflow runs it is
    ///     currently executing — instead of building a second one beside them.
    /// </summary>
    internal const string WorkflowManagerResourceKey = "workflow-manager";

    /// <summary>Reuse-key prefix of the LlmQuery book-search MCP client; the suffix is base URL and exam type.</summary>
    internal const string LlmQueryMcpClientResourceKeyPrefix = "mcp:llmquery:";

    /// <summary>Reuse-key prefix of the sandbox MCP client; see <see cref="SandboxMcpClientResourceKey"/>.</summary>
    internal const string SandboxMcpClientResourceKeyPrefix = "mcp:sandbox:";

    /// <summary>Reuse key of the Copilot hosted web-search MCP session.</summary>
    internal const string HostedSearchResourceKey = "hosted-search";

    /// <summary>
    ///     The sandbox MCP client's reuse key: the session it is bound to and the app identity it
    ///     connects as. Both are connect-time-frozen on the client, so either changing is a different
    ///     client; the mode's tool allow-list is not part of it (a selection over the same client).
    /// </summary>
    internal static string SandboxMcpClientResourceKey(string sessionId, string appId) =>
        $"{SandboxMcpClientResourceKeyPrefix}{sessionId}:{appId}";

    /// <summary>
    ///     What the conversation's PREVIOUS configuration published under <paramref name="key"/>, or
    ///     <c>null</c> when there is no switch in flight (a first creation), nothing was published under
    ///     that key, or what was is not a <typeparamref name="T"/>.
    /// </summary>
    /// <remarks>
    ///     Returning an instance from here and putting it back in the new
    ///     <c>AgentCreationResult.ReusableResources</c> is the whole reuse protocol: the pool disposes
    ///     exactly what the old entry held and the new result does not, so keeping a tool alive is
    ///     returning it and ending one is leaving it out.
    /// </remarks>
    internal static T? ReusedResource<T>(MultiTurnAgentPool.AgentSwitchContext? existing, string key)
        where T : class, IAsyncDisposable =>
        existing is not null && existing.Resources.TryGetValue(key, out var resource) ? resource as T : null;

    internal static GenerateReplyOptions ApplyPrimaryOutputTokens(
        GenerateReplyOptions options,
        AgentOutputTokenPolicy policy,
        bool useDelegatedFallback = false
    ) => policy.ApplyPrimary(options, useDelegatedFallback);

    internal static GenerateReplyOptions ApplyDelegatedOutputTokens(
        GenerateReplyOptions? options,
        AgentOutputTokenPolicy policy
    ) => policy.ApplyDelegated(options);

    internal static SubAgentOptions ApplyDelegatedOutputTokens(
        SubAgentOptions options,
        AgentOutputTokenPolicy policy
    ) => policy.ApplyDelegated(options);

    /// <summary>
    /// Builds the root collaboration handle for one conversation, or returns null when collaboration
    /// resolves to off for its chat mode.
    /// </summary>
    /// <remarks>
    /// Extracted from the conversation factory so the mode default is not merely DECLARED by
    /// <see cref="ModeCapabilities.Collaboration"/> but demonstrably REACHES
    /// <see cref="AgentCollaborationHostOptions.ResolveForMode"/>: a correct predicate wired to a
    /// hard-coded <c>false</c> would still leave every mode on the legacy surface, and a test of the
    /// predicate alone cannot tell the two apart. The conversation's own threadId is the collaboration
    /// id — deliberately reusing the identity the store already keys on rather than minting a second
    /// one — so a resumed conversation rejoins the same logical collaboration.
    /// <para>
    /// Keyed on the mode's CAPABILITIES rather than its id: a mode asks for the collaboration surface
    /// by selecting one of its tools (<c>subagents:CheckAgents</c> and friends), so a copy of a
    /// collaborating mode collaborates too. The old <c>modeId == "workspace-agent"</c> default gave a
    /// copy the legacy surface no matter what it selected.
    /// </para>
    /// </remarks>
    internal static AgentCollaborationSetup? CreateRootCollaboration(
        AgentCollaborationHostOptions hostOptions,
        ModeCapabilities caps,
        string threadId,
        string? rootAgentName = null
    ) =>
        hostOptions.ResolveForMode(defaultEnabled: caps.Collaboration) is { } collabOptions
            ? AgentCollaborationSetup.CreateRoot(
                collabOptions,
                collaborationId: threadId,
                agentId: threadId,
                // Null or blank falls through to AgentCollaborationSetup.DefaultRootName. The old
                // literal "conversation" named the thread, not an agent, so no model was ever told it.
                name: rootAgentName
            )
            : null;

    /// <summary>
    /// Carries conversation-wide review policy into a workflow controller's delegate options. The
    /// controller keeps ownership of workflow-local name routing, metadata, and gates; only the
    /// conversation's type-based routing authority, reasoning floor and the host's question-tool
    /// switch cross this boundary. Without the switch, a workflow delegate on an unattended host
    /// could still park the run on a question nobody answers.
    /// </summary>
    internal static SubAgentOptions ApplyConversationSubAgentPolicyToController(
        SubAgentOptions controllerOptions,
        SubAgentOptions? conversationOptions
    )
    {
        ArgumentNullException.ThrowIfNull(controllerOptions);
        return conversationOptions is null
            ? controllerOptions
            : controllerOptions with
            {
                ConversationEffortFloor = conversationOptions.ConversationEffortFloor,
                SpawnTypeModelSelectionResolver = conversationOptions.SpawnTypeModelSelectionResolver,
                IncludeAskUserQuestionTool = conversationOptions.IncludeAskUserQuestionTool,
            };
    }

    /// <summary>
    /// Attaches one conversation-scoped characteristics factory to every template while preserving
    /// template-specific agents for inherited model routing.
    /// </summary>
    /// <remarks>
    /// A spawn that ends up on the parent's model — inherited, or an explicit/tier model the factory could
    /// not route and fell back on (<see cref="SubAgentProviderAgent.UseParentModel"/>) — gets a FRESH,
    /// owned agent from the template rather than the parent's provider instance. No child ever holds the
    /// parent loop's provider, which is what lets the loop own and dispose it on an in-place switch.
    /// </remarks>
    internal static SubAgentOptions ApplyCharacteristicsAgentFactory(
        SubAgentOptions options,
        Func<SubAgentCharacteristics, SubAgentProviderAgent> characteristicsAgentFactory
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(characteristicsAgentFactory);

        return options with
        {
            Templates = options.Templates.ToDictionary(
                entry => entry.Key,
                entry =>
                    entry.Value with
                    {
                        CharacteristicsAgentFactory = characteristics =>
                        {
                            var provider = characteristicsAgentFactory(characteristics);
                            return
                                (characteristics.IsModelExplicitlySelected || characteristics.IsModelTierResolved)
                                && !provider.UseParentModel
                                ? provider
                                : provider with
                                {
                                    Agent = entry.Value.AgentFactory(),
                                    OwnsAgent = true,
                                };
                        },
                    },
                StringComparer.Ordinal
            ),
        };
    }

    /// <summary>
    /// Fills <see cref="SubAgentOptions.DefaultConversationStoreFactory"/> with the sample's shared
    /// conversation store when the options don't already specify one, so spawned sub-agents persist
    /// their transcripts (keyed per <c>subagent-{agentId}</c> thread) and can be replayed via the
    /// existing conversation-messages endpoint. This only supplies the FALLBACK: a template that sets
    /// its own <see cref="SubAgentTemplate.ConversationStoreFactory"/> — or options that already carry a
    /// <see cref="SubAgentOptions.DefaultConversationStoreFactory"/> — still wins, so the options are
    /// returned unchanged in that case.
    /// <para>
    /// The shared store is handed to children through a
    /// <see cref="NonOwningConversationStore"/> decorator so a child can
    /// never dispose it: <see cref="SubAgentManager"/> disposes a child store that is
    /// <see cref="IAsyncDisposable"/>, and every child shares this one application-wide store.
    /// </para>
    /// <para>
    /// When <paramref name="stampProvenance"/> is set, the fallback is installed as a
    /// <see cref="SubAgentOptions.ProvenanceAwareConversationStoreFactory"/> instead (#275): the
    /// SPAWNING manager — not this root call — hands the factory the child's ACTUAL parent thread and
    /// a describe over ITS OWN roster, so a grandchild (an agent whose spawning manager's own parent is
    /// itself a sub-agent) is stamped with its real parent and its live snapshot resolves. The previous
    /// shape captured a single (parentThreadId, describeChild) pair here at the root, which mislabelled
    /// every agent below the first level and left its snapshot null.
    /// </para>
    /// </summary>
    public static SubAgentOptions ApplyDefaultSubAgentStore(
        SubAgentOptions options,
        IConversationStore store,
        bool stampProvenance = false
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);

        // Only supply the fallback: a store already resolved for a child (either factory) still wins.
        if (
            options.DefaultConversationStoreFactory is not null
            || options.ProvenanceAwareConversationStoreFactory is not null
        )
        {
            return options;
        }

        // Wrap the shared store in a non-owning decorator so a child can NEVER dispose it: SubAgentManager
        // disposes a child store that is IAsyncDisposable during spawn-cleanup/restart/completion/rollback,
        // and every child shares this one application-wide store. The wrapper implements neither
        // IDisposable nor IAsyncDisposable, so those ownership checks all skip it.
        if (!stampProvenance)
        {
            return options with { DefaultConversationStoreFactory = _ => new NonOwningConversationStore(store) };
        }

        // #275: provenance is resolved per SPAWNING manager, never captured once here at the root. The
        // manager supplies the child's real parent thread and a describe over its own live roster, so a
        // grandchild's stamp names its actual parent and its snapshot resolves (activating the terminal /
        // RemovalMarker merge path in SubAgentProvenance.Build for the first time on those agents).
        return options with
        {
            ProvenanceAwareConversationStoreFactory = (childThreadId, parentThreadId, describeChild) =>
                new NonOwningConversationStore(
                    store,
                    provenanceThreadId: string.IsNullOrWhiteSpace(parentThreadId) ? null : childThreadId,
                    provenance: string.IsNullOrWhiteSpace(parentThreadId)
                        ? null
                        : () => SubAgentProvenance.Build(parentThreadId, describeChild(childThreadId))
                ),
        };
    }

    /// <summary>
    /// Registers the <c>GetAgentTranscript</c> tool for <paramref name="readerAgentId"/> and, in the same
    /// step, arranges for every agent BELOW it to get its own instance instead of inheriting this one
    /// (#244).
    /// </summary>
    /// <remarks>
    /// The parts are one operation because doing only the first is a privilege escalation and doing only
    /// the second is a dead tool. <see cref="AgentTranscriptToolProvider"/> is bound to ONE reader, so an
    /// inherited copy would hand every descendant its ancestor's reach over the whole hierarchy — hence
    /// the exclusion from inheritance. But an excluded tool that is registered only on the root leaves
    /// every deeper ancestor unable to read the children it is genuinely above, which is the visibility
    /// the feature exists for. <see cref="SubAgentOptions.ChildToolProviderFactory"/> closes that: each
    /// spawned participant is handed a provider bound to ITSELF, so reach always matches the reader.
    /// Existing exclusions are unioned, never replaced.
    /// </remarks>
    /// <param name="registry">The reader's own function registry.</param>
    /// <param name="subAgentOptions">The reader's sub-agent options, or null when it spawns none.</param>
    /// <param name="hierarchy">The shared hierarchy/authorization service both surfaces resolve through.</param>
    /// <param name="threadId">The conversation whose hierarchy these readers belong to.</param>
    /// <param name="readerAgentId">The collaboration id of the agent owning <paramref name="registry"/>.</param>
    /// <returns>The options with the tool excluded from inheritance and re-bound per child.</returns>
    internal static SubAgentOptions? RegisterAgentTranscriptTool(
        FunctionRegistry registry,
        SubAgentOptions? subAgentOptions,
        AgentHierarchyService hierarchy,
        string threadId,
        string readerAgentId
    )
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(hierarchy);

        _ = registry.AddProvider(new AgentTranscriptToolProvider(hierarchy, threadId, readerAgentId));

        return subAgentOptions is null
            ? null
            : subAgentOptions with
            {
                NonInheritedToolNames =
                [
                    .. subAgentOptions.NonInheritedToolNames ?? [],
                    .. AgentTranscriptToolProvider.ToolNames,
                ],
                ChildToolProviderFactory = childAgentId => new AgentTranscriptToolProvider(
                    hierarchy,
                    threadId,
                    childAgentId
                ),
            };
    }

    internal static SubAgentSessionBinding BindConversationSubAgents(
        SandboxSessionRegistry registry,
        string sessionId,
        string conversationId,
        IReadOnlyDictionary<string, SubAgentTemplate> templates,
        Func<IStreamingAgent> agentFactory,
        Func<SubAgentCharacteristics, SubAgentProviderAgent> characteristicsAgentFactory
    )
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.AddOrUpdateSubAgentBinding(
            sessionId,
            conversationId,
            templates,
            agentFactory,
            characteristicsAgentFactory
        );
    }

    internal static async Task<SubAgentOptions?> BuildSubAgentOptionsAsync(
        bool isTestMode,
        ITestAgentBuilder testAgentBuilder,
        ILoggerFactory loggerFactory,
        Func<IStreamingAgent> providerAgentFactory,
        Func<SubAgentCharacteristics, SubAgentProviderAgent> characteristicsAgentFactory,
        SandboxSession? sandboxSession,
        WorkspaceSubAgentLoader workspaceLoader,
        MarketplaceSubAgentLoader marketplaceLoader,
        IWorkspaceStore workspaceStore,
        Microsoft.Extensions.Logging.ILogger logger,
        AgentProfile mode,
        bool includeAskUserQuestionTool = true,
        bool includeNotifyClientTool = true
    )
    {
        // Base catalog: mock providers go through the ITestAgentBuilder seam (built-ins by default,
        // or scripted templates an E2E test injected); real providers start from the shared built-ins.
        var baseOptions = isTestMode
            ? testAgentBuilder.CreateSubAgentOptions(loggerFactory, providerAgentFactory)
            : new SubAgentOptions
            {
                Templates = BuiltInSubAgentTemplates.Create(providerAgentFactory),
                MaxConcurrentSubAgents = BuiltInSubAgentTemplates.DefaultMaxConcurrentSubAgents,
            };

        // No sandbox session (e.g. a non-workspace chat, or an E2E scenario with no gateway) means
        // nothing to discover. Preserve the base catalog and only attach the conversation factory.
        if (baseOptions is null)
        {
            return null;
        }

        // The client-tool switches apply to the whole tree, test seam included: an unattended host or a
        // headless conversation must not have a child park the run on a question either.
        baseOptions = baseOptions with
        {
            IncludeAskUserQuestionTool = includeAskUserQuestionTool,
            IncludeNotifyClientTool = includeNotifyClientTool,
        };

        // #670: a FRESH sink per conversation, so a run's measurements are that run's. The library
        // stamps the snapshot into the conversation's own metadata, which is what makes the eval able
        // to read a run's coordination cost back offline from an archived store rather than from logs.
        baseOptions = baseOptions with
        {
            Instrumentation = new SubAgentInstrumentation(),
        };

        if (sandboxSession is null)
        {
            return ApplyCharacteristicsAgentFactory(
                ApplyModeSubAgentPolicy(
                    ApplyModeRequiredTools(ApplyModeSubAgentPrompt(baseOptions, mode), mode, logger),
                    mode,
                    logger
                ),
                characteristicsAgentFactory
            );
        }

        var templates = new Dictionary<string, SubAgentTemplate>(baseOptions.Templates, StringComparer.Ordinal);
        await EnrichWithWorkspaceCatalogAsync(
                templates,
                providerAgentFactory,
                characteristicsAgentFactory,
                sandboxSession,
                workspaceLoader,
                marketplaceLoader,
                workspaceStore,
                logger
            )
            .ConfigureAwait(false);

        // Folded AFTER enrichment so the fragment lands on every tier uniformly — built-in,
        // workspace-discovered, and marketplace templates alike.
        return ApplyCharacteristicsAgentFactory(
            ApplyModeSubAgentPolicy(
                ApplyModeRequiredTools(
                    ApplyModeSubAgentPrompt(baseOptions with { Templates = templates }, mode),
                    mode,
                    logger
                ),
                mode,
                logger
            ),
            characteristicsAgentFactory
        );
    }

    /// <summary>
    /// Applies a mode's conversation-wide child reasoning floor and authoritative
    /// <c>subagent_type</c>-to-tier policy. Null fields leave the options untouched. The type map
    /// and fallback are captured into immutable snapshots so later user-mode updates affect only
    /// newly built conversations.
    /// </summary>
    internal static SubAgentOptions ApplyModeSubAgentPolicy(
        SubAgentOptions options,
        AgentProfile mode,
        Microsoft.Extensions.Logging.ILogger? logger = null
    )
    {
        var applied = options;
        if (!string.IsNullOrWhiteSpace(mode.SubAgentReasoningEffort))
        {
            if (ConversationRootReasoningEffort.TryParse(mode.SubAgentReasoningEffort, out var effort))
            {
                applied = applied with { ConversationEffortFloor = effort };
            }
            else
            {
                logger?.LogWarning(
                    "Mode {ModeId} has unsupported SubAgentReasoningEffort {ReasoningEffort}; the child effort floor is omitted",
                    mode.Id,
                    mode.SubAgentReasoningEffort
                );
            }
        }

        var routing = mode.SubAgentModelIntelligenceByType;
        var fallbackTier = mode.DefaultSubAgentModelIntelligence;
        if (routing is not null || fallbackTier is not null)
        {
            var snapshot = routing is null
                ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(routing, StringComparer.OrdinalIgnoreCase);
            applied = applied with
            {
                SpawnTypeModelSelectionResolver = subagentType =>
                    snapshot.TryGetValue(subagentType, out var tier)
                        ? new SubAgentSpawnModelSelection(null, tier, "type-policy")
                    : fallbackTier is { } fallback
                    && subagentType.StartsWith("code-reviewer:", StringComparison.OrdinalIgnoreCase)
                        ? new SubAgentSpawnModelSelection(null, fallback, "type-policy-default")
                    : null,
            };
        }

        return applied;
    }

    /// <summary>
    /// Resolves the mode's <c>SubAgentRequiredTools</c> patterns (#623) onto
    /// <see cref="SubAgentOptions.RequiredToolNames"/> — the names unioned into every spawn's toolset
    /// AFTER its template's <c>tools:</c> restriction, at every spawn depth (the options travel to
    /// child managers verbatim). A mode without the property returns the options INSTANCE unchanged,
    /// keeping today's behavior byte-for-byte; the mode-exposure intersection happens at spawn time,
    /// where the union is bounded by the parent's actual contracts. A pattern that expands to
    /// nothing usable (a dynamic-group wildcard like <c>sandbox:*</c>, or a typo'd group) is logged
    /// as a Warning naming the mode and the pattern — an operator hand-editing Prompts.yaml must be
    /// able to tell an enforced mode from a typo'd one (#623 review F-004).
    /// </summary>
    internal static SubAgentOptions ApplyModeRequiredTools(
        SubAgentOptions options,
        AgentProfile mode,
        Microsoft.Extensions.Logging.ILogger? logger = null
    )
    {
        var resolved = ModeSubAgentRequiredTools.Resolve(
            mode.SubAgentRequiredTools,
            onUnresolved: pattern =>
                logger?.LogWarning(
                    "Mode {ModeId} SubAgentRequiredTools pattern {Pattern} did not resolve to any tool and will not be enforced",
                    mode.Id,
                    pattern
                )
        );
        return resolved is null ? options : options with { RequiredToolNames = resolved };
    }

    /// <summary>
    /// Whether any live (not Completed/Removed) board task — at any nesting depth — is assigned to
    /// <paramref name="agentName"/>. The host half of the #623 warning floor's second trigger: a
    /// dispatch prompt may never mention the board while the primary has already assigned a task to
    /// the spawned agent's name.
    /// </summary>
    /// <remarks>
    /// The probe is called with the SPAWN name. Once <see cref="TodoBoardIdentityWiring"/> is attached
    /// the board stores the canonical <c>agent-N</c> in <see cref="TaskManager.TaskItem.Assignee"/> and
    /// the name the lead typed in <see cref="TaskManager.TaskItem.AssigneeDisplayName"/>, so the name is
    /// matched against the display name as well as the identifier. Comparing it to the identifier alone
    /// could never match a resolved assignment, and the warning went silent exactly where it was meant
    /// to fire.
    /// </remarks>
    internal static bool HasOpenTaskAssignedTo(TaskManager taskManager, string agentName)
    {
        ArgumentNullException.ThrowIfNull(taskManager);
        if (string.IsNullOrWhiteSpace(agentName))
        {
            return false;
        }

        return taskManager.GetTasks().Any(task => HasOpenAssignment(task, agentName));

        static bool HasOpenAssignment(TaskManager.TaskItem task, string agentName) =>
            (
                task.Status is not TaskManager.TaskStatus.Completed and not TaskManager.TaskStatus.Removed
                // Case-insensitive: agent names are human-typed on both sides (assign-task's
                // assignee and the spawn's name), and a casing mismatch silencing the warning is
                // exactly the #623 failure shape.
                && (
                    string.Equals(task.AssigneeDisplayName, agentName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(task.Assignee, agentName, StringComparison.OrdinalIgnoreCase)
                )
            ) || task.SubTasks.Any(sub => HasOpenAssignment(sub, agentName));
    }

    /// <summary>
    /// Folds the mode's sub-agent prompt fragment (#610) into EVERY template's
    /// <see cref="SubAgentTemplate.SystemPrompt"/> at catalog build time. This is the fold point
    /// on purpose: the child prompt is read from the template in exactly one place
    /// (<c>SubAgentManager</c>'s spawn path), and a template-level fold survives the
    /// workflow-controller hop (<see cref="BuiltInSubAgentTemplates.CreateWorkflowControllerTemplates(IReadOnlyDictionary{string, SubAgentTemplate}, Func{IStreamingAgent})"/>
    /// preserves SystemPrompt) — unlike anything carried via <c>CharacteristicsAgentFactory</c>,
    /// which is model-only and deliberately dropped on that hop. A mode with no fragment returns
    /// the options INSTANCE unchanged, keeping today's behavior byte-for-byte.
    /// </summary>
    internal static SubAgentOptions ApplyModeSubAgentPrompt(SubAgentOptions options, AgentProfile mode)
    {
        if (string.IsNullOrWhiteSpace(mode.SubAgentPrompt))
        {
            return options;
        }

        return options with
        {
            Templates = options.Templates.ToDictionary(
                entry => entry.Key,
                entry =>
                    entry.Value with
                    {
                        SystemPrompt = ModeSubAgentPrompt.Fold(
                            entry.Value.SystemPrompt,
                            mode.SubAgentPrompt,
                            mode.SubAgentPromptPlacement
                        ),
                    },
                StringComparer.Ordinal
            ),
        };
    }

    /// <summary>
    ///     Layers workspace-discovered and marketplace sub-agents onto a base catalog
    ///     <paramref name="templates"/> in three tiers of decreasing trust/richness, each only
    ///     filling keys the prior tier left open:
    ///     <list type="number">
    ///       <item>Base catalog (built-ins / scripted) — already present, always wins.</item>
    ///       <item>Workspace-discovered files — the gateway found a real agent markdown in the
    ///         workspace; it carries the agent's full instruction body. The base catalog still wins.</item>
    ///       <item>Marketplace catalog — agents the UI's marketplace browser lists but that were never
    ///         materialised as workspace files. Best-effort prompt only, so they FILL GAPS left by the
    ///         tiers above. This is what makes a browsable marketplace agent a spawnable subagent_type.</item>
    ///     </list>
    ///     Every loader is best-effort (logs + returns empty on failure), so none of this can throw or
    ///     abort agent creation.
    /// </summary>
    private static async Task EnrichWithWorkspaceCatalogAsync(
        IDictionary<string, SubAgentTemplate> templates,
        Func<IStreamingAgent> providerAgentFactory,
        Func<SubAgentCharacteristics, SubAgentProviderAgent> characteristicsAgentFactory,
        SandboxSession sandboxSession,
        WorkspaceSubAgentLoader workspaceLoader,
        MarketplaceSubAgentLoader marketplaceLoader,
        IWorkspaceStore workspaceStore,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        // Workspace file-discovery and the marketplace catalog are independent gateway round-trips.
        // Fetch them concurrently so the (sync-over-async) blocking window is one round-trip, not two.
        // Both loaders are best-effort (log + return empty on failure), so neither task faults; the
        // dictionary is mutated only AFTER both complete, so the in-order merge stays single-threaded.
        var discoveredTask = workspaceLoader.LoadWithCharacteristicsAsync(
            sandboxSession,
            providerAgentFactory,
            characteristicsAgentFactory
        );
        var marketplaceTask = LoadMarketplaceSubAgentsAsync(
            marketplaceLoader,
            workspaceStore,
            sandboxSession.WorkspaceId,
            providerAgentFactory,
            logger
        );

        _ = await Task.WhenAll(discoveredTask, marketplaceTask).ConfigureAwait(false);

        // Merge in precedence order: built-in (already present) > workspace file > marketplace.
        WorkspaceSubAgentLoader.MergeBuiltInWins(templates, discoveredTask.Result, logger);
        MarketplaceSubAgentLoader.MergeFillGaps(templates, marketplaceTask.Result, logger);
    }

    /// <summary>
    /// Resolves the workspace's enabled marketplaces and loads their catalog agents as one awaitable,
    /// so it can run concurrently with workspace file-discovery in
    /// <see cref="EnrichWithWorkspaceCatalogAsync"/>. Best-effort throughout.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, SubAgentTemplate>> LoadMarketplaceSubAgentsAsync(
        MarketplaceSubAgentLoader marketplaceLoader,
        IWorkspaceStore workspaceStore,
        string workspaceId,
        Func<IStreamingAgent> providerAgentFactory,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        var marketplaces = await ResolveWorkspaceMarketplacesAsync(workspaceStore, workspaceId, logger)
            .ConfigureAwait(false);

        return await marketplaceLoader.LoadAsync(marketplaces, providerAgentFactory).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the marketplace aliases enabled for <paramref name="workspaceId"/> so the marketplace
    /// sub-agent bridge only exposes agents from marketplaces this workspace actually enabled. Returns
    /// null (gateway default set) when the workspace is unknown or enables none, and never throws —
    /// catalog enrichment is best-effort.
    /// </summary>
    private static async Task<IReadOnlyList<string>?> ResolveWorkspaceMarketplacesAsync(
        IWorkspaceStore workspaceStore,
        string workspaceId,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        try
        {
            var workspace = await workspaceStore.GetAsync(workspaceId).ConfigureAwait(false);
            return workspace?.Marketplaces is { Count: > 0 } selected ? selected : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to resolve marketplaces for workspace {WorkspaceId}; using the gateway default set.",
                workspaceId
            );
            return null;
        }
    }

    /// <summary>
    /// Seeds the workspace's root instruction file (AGENTS.md, else CLAUDE.md) into the system
    /// prompt at agent build, so the model has the workspace's high-priority instructions on turn 1
    /// WITHOUT having to read any file. The content is fetched THROUGH the gateway via the typed
    /// Sandbox SDK (<see cref="SandboxSessionRegistry.ReadWorkspaceFileAsync"/>, which addresses the
    /// file by its workspace-relative path): the local-host backend cannot read the container's
    /// <c>/workspace</c> filesystem, and this path is race-free (it does
    /// not depend on the async discovery webhook, which fires after the system prompt is built).
    /// AGENTS.md takes precedence over CLAUDE.md — the first file that exists is injected and the
    /// search stops. Returns an empty string when neither exists, the session has no host path, or
    /// the read fails; every failure is logged and swallowed — seeding is a best-effort enrichment,
    /// never a precondition for the chat session.
    /// </summary>
    private static string TryBuildRootContextSuffix(
        SandboxSessionRegistry sandboxRegistry,
        SandboxSession sandboxSession,
        ContextDiscoveryFormatter formatter,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        const string ContextFileKind = "context_file";

        if (string.IsNullOrWhiteSpace(sandboxSession.HostPath))
        {
            return string.Empty;
        }

        // The workspace mount root inside the sandbox (e.g. "/workspace"). Root instruction files
        // sit directly under it; AGENTS.md wins over CLAUDE.md when both are present.
        var baseDir = sandboxSession.HostPath.TrimEnd('/', '\\');
        string[] candidates = ["AGENTS.md", "CLAUDE.md"];

        foreach (var name in candidates)
        {
            var path = $"{baseDir}/{name}";

            string? content;
            try
            {
                // Bound this sync-over-async gateway read so a slow/unresponsive gateway can't park a
                // thread-pool thread for the HttpClient default (100s) on every agent creation.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                content = sandboxRegistry
                    .ReadWorkspaceFileAsync(sandboxSession.SessionId, path, cts.Token)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception ex)
            {
                // A thrown read (timeout / transport) means the gateway is unreachable, not that the
                // file is merely absent (a missing file returns null, handled below). Abandon the whole
                // seed instead of spending another bounded wait on the next candidate.
                logger.LogWarning(
                    ex,
                    "Failed to read workspace root context file {Path} for session {SessionId}; gateway unreachable, skipping root context seed.",
                    path,
                    sandboxSession.SessionId
                );
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var block = formatter.BuildSystemPromptBlock(path, content, truncated: false);
            if (string.IsNullOrEmpty(block))
            {
                continue;
            }

            // Mark the seeded file as seen so a same-file delivery on the webhook side (the gateway
            // re-emits the root path right after session creation) is dropped by the injector —
            // otherwise the model would see the file twice on turn 1. Marked under the session-level
            // sentinel (the root seed is not attributed to any sub-agent), matching the injector's
            // fallback-path dedup target.
            _ = sandboxRegistry.TryMarkDiscoverySeen(
                sandboxSession.SessionId,
                SandboxSessionRegistry.SessionDiscoveryTarget,
                ContextFileKind,
                path
            );

            logger.LogInformation(
                "Seeded workspace root context file {Path} ({Length} chars) into the system prompt for session {SessionId}.",
                path,
                content.Length,
                sandboxSession.SessionId
            );

            return "\n\n" + block;
        }

        return string.Empty;
    }

    private static int ResolveCodexMcpPort()
    {
        if (
            int.TryParse(Environment.GetEnvironmentVariable("CODEX_MCP_PORT"), out var port)
            && port > 0
            && port <= 65535
        )
        {
            if (IsPortAvailable(port))
            {
                return port;
            }

            var fallbackPort = FindFreeTcpPort();
            Log.Warning(
                "Configured CODEX_MCP_PORT {ConfiguredPort} is already in use. Falling back to port {FallbackPort}.",
                port,
                fallbackPort
            );
            return fallbackPort;
        }

        const int defaultPort = 39200;
        if (IsPortAvailable(defaultPort))
        {
            return defaultPort;
        }

        var fallback = FindFreeTcpPort();
        Log.Warning(
            "Default CODEX_MCP_PORT {DefaultPort} is already in use. Falling back to port {FallbackPort}.",
            defaultPort,
            fallback
        );
        return fallback;
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static int FindFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var assignedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return assignedPort;
    }

    /// <summary>
    ///     Decides whether Vite.AspNetCore should spawn/supervise its own "npm run dev" child
    ///     (AutoRun). Defaults to true (unchanged single-process behavior). Set VITE_AUTO_RUN=false
    ///     when an external process is already running (or will run) its own Vite dev server against
    ///     this backend instance, to avoid a double-spawn race on the same dev-server port. Not used
    ///     by publish-launch.ps1 — that script publishes a static build and never starts a Vite dev
    ///     server at all.
    /// </summary>
    private static bool ResolveViteAutoRun() =>
        !string.Equals(
            Environment.GetEnvironmentVariable("VITE_AUTO_RUN"),
            "false",
            StringComparison.OrdinalIgnoreCase
        );

    /// <summary>
    ///     Returns true when recording is explicitly enabled via query string (record=1 or record=true).
    /// </summary>
    internal static bool IsRecordingEnabled(string? recordValue)
    {
        return recordValue is not null
            && (
                string.Equals(recordValue, "1", StringComparison.Ordinal)
                || string.Equals(recordValue, "true", StringComparison.OrdinalIgnoreCase)
            );
    }

    /// <summary>
    ///     Completes a WebSocket handshake, echoing the application subprotocol when the client
    ///     offered it (#342). RFC 6455 lets the server select at most one of the subprotocols the
    ///     client listed, and the credential token is never a candidate:
    ///     <see cref="IdentityMiddleware.PromoteWebSocketCredential" /> has already consumed and
    ///     removed it by the time this runs, so only application subprotocols remain.
    /// </summary>
    private static Task<System.Net.WebSockets.WebSocket> AcceptNegotiatedWebSocketAsync(HttpContext context)
    {
        var subProtocol = IdentityMiddleware.NegotiateWebSocketSubProtocol(context.Request);
        return subProtocol is null
            ? context.WebSockets.AcceptWebSocketAsync()
            : context.WebSockets.AcceptWebSocketAsync(subProtocol);
    }

    private static ClaudeAgentLoop CreateClaudeAgentLoop(
        string threadId,
        AgentProfile mode,
        string? requestResponseDumpFileName,
        IConversationStore conversationStore,
        ILoggerFactory loggerFactory,
        string? llmQueryMcpBaseUrl,
        string? llmQueryMcpExamType,
        string? mockBaseUrlOverride = null,
        string? mockAuthTokenOverride = null,
        MultiTurnLifecycleServices? lifecycleServices = null
    )
    {
        // Build AllowedTools from mode's enabled tools:
        // null = use defaults, empty = no built-in tools (MCP only), non-empty = specific tools
        var allowedTools =
            mode.EnabledTools == null ? "Read,WebSearch,WebFetch"
            : mode.EnabledTools.Count > 0 ? string.Join(",", mode.EnabledTools)
            : string.Empty;

        // claude-agent-sdk CLI v0.1.55 does not recognize --no-checkpoints /
        // --no-session-persistence. Setting DisableCheckpoints / DisableSessionPersistence makes
        // the CLI exit immediately with "unknown option", which surfaces to the chat client as
        // "the agent completes with no assistant content rendered" (issue #29).
        var claudeOptions = new ClaudeAgentSdkOptions
        {
            // Match the generic MultiTurnAgentLoop cap above so the Claude SDK provider path allows
            // the same longer agentic runs in this sample.
            MaxTurnsPerRun = 150,
            AllowedTools = allowedTools,
            BaseUrl = string.IsNullOrWhiteSpace(mockBaseUrlOverride) ? null : mockBaseUrlOverride,
            AuthToken = string.IsNullOrWhiteSpace(mockAuthTokenOverride) ? null : mockAuthTokenOverride,
            DisableExperimentalBetas = !string.IsNullOrWhiteSpace(mockBaseUrlOverride),
        };

        var mcpServers = BuildLlmQueryMcpServers(threadId, llmQueryMcpBaseUrl, llmQueryMcpExamType);

        var modelId = Environment.GetEnvironmentVariable("CLAUDE_MODEL") ?? "claude-sonnet-4-6";

        return new ClaudeAgentLoop(
            claudeOptions,
            mcpServers,
            threadId: threadId,
            systemPrompt: ComposeCliProviderSystemPrompt(conversationStore, threadId, mode.SystemPrompt, loggerFactory),
            defaultOptions: new GenerateReplyOptions
            {
                ModelId = modelId,
                RequestResponseDumpFileName = requestResponseDumpFileName,
                PromptCaching = PromptCachingMode.Auto,
            },
            store: conversationStore,
            logger: loggerFactory.CreateLogger<ClaudeAgentLoop>(),
            loggerFactory: loggerFactory,
            persistRunLedger: true,
            lifecycleServices: lifecycleServices
        );
    }

    private static CopilotAgentLoop CreateCopilotAgentLoop(
        string threadId,
        AgentProfile mode,
        FunctionRegistry functionRegistry,
        string? requestResponseDumpFileName,
        IConversationStore conversationStore,
        ILoggerFactory loggerFactory,
        string? mockBaseUrlOverride = null,
        string? mockApiKeyOverride = null,
        IReadOnlyDictionary<string, McpServerConfig>? extraMcpServers = null,
        string? workingDirectoryOverride = null,
        MultiTurnLifecycleServices? lifecycleServices = null,
        IReadOnlyList<string>? additionalEnabledTools = null,
        Func<
            CopilotSdkOptions,
            Microsoft.Extensions.Logging.ILogger?,
            AchieveAi.LmDotnetTools.CopilotSdkProvider.Agents.ICopilotSdkClient
        >? clientFactory = null
    )
    {
        var copilotCliPath = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH") ?? "copilot";
        var copilotCliMinVersion = Environment.GetEnvironmentVariable("COPILOT_CLI_MIN_VERSION") ?? "0.0.410";
        var model = Environment.GetEnvironmentVariable("COPILOT_MODEL") ?? "claude-sonnet-4.5";
        var apiKey = Environment.GetEnvironmentVariable("COPILOT_API_KEY");
        var baseUrl = Environment.GetEnvironmentVariable("COPILOT_BASE_URL");
        var workingDirectory = Environment.GetEnvironmentVariable("COPILOT_WORKING_DIRECTORY");
        var rpcTraceFileFromEnv = Environment.GetEnvironmentVariable("COPILOT_RPC_TRACE_FILE");
        var rpcTraceEnabledFromEnv =
            bool.TryParse(
                Environment.GetEnvironmentVariable("COPILOT_RPC_TRACE_ENABLED"),
                out var parsedRpcTraceEnabled
            ) && parsedRpcTraceEnabled;
        var modelAllowlistProbeEnabled =
            !bool.TryParse(
                Environment.GetEnvironmentVariable("COPILOT_MODEL_ALLOWLIST_PROBE_ENABLED"),
                out var parsedModelProbe
            ) || parsedModelProbe;
        var defaultPermissionDecision =
            Environment.GetEnvironmentVariable("COPILOT_DEFAULT_PERMISSION_DECISION") ?? "allow";

        var sessionId = !string.IsNullOrWhiteSpace(requestResponseDumpFileName)
            ? Path.GetFileName(requestResponseDumpFileName)
            : $"{threadId}-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfff}";
        var traceFilePath =
            !string.IsNullOrWhiteSpace(requestResponseDumpFileName) ? $"{requestResponseDumpFileName}.copilot.rpc.jsonl"
            : string.IsNullOrWhiteSpace(rpcTraceFileFromEnv) ? null
            : rpcTraceFileFromEnv;
        var enableRpcTrace = rpcTraceEnabledFromEnv || !string.IsNullOrWhiteSpace(requestResponseDumpFileName);
        if (enableRpcTrace && string.IsNullOrWhiteSpace(traceFilePath))
        {
            var logsDir = Path.Combine(AppContext.BaseDirectory, "logs");
            _ = Directory.CreateDirectory(logsDir);
            traceFilePath = Path.Combine(logsDir, $"copilot-rpc-{sessionId}.jsonl");
        }

        // Per-spawn mock overrides take precedence over the host-process env vars so the
        // copilot-mock provider can target the in-process MockProviderHost without polluting
        // the parent process's COPILOT_BASE_URL.
        var effectiveBaseUrl = string.IsNullOrWhiteSpace(mockBaseUrlOverride) ? baseUrl : mockBaseUrlOverride;
        var effectiveApiKey = string.IsNullOrWhiteSpace(mockApiKeyOverride) ? apiKey : mockApiKeyOverride;
        // The Copilot CLI's model allowlist probe phones home to GitHub before the first turn —
        // the mock host doesn't implement it, so disable the probe whenever a mock URL is set.
        var effectiveModelAllowlistProbeEnabled =
            string.IsNullOrWhiteSpace(mockBaseUrlOverride) && modelAllowlistProbeEnabled;

        // Workspace Agent mode supplies an explicit working directory (the sandbox host path);
        // otherwise fall back to the env-configured value.
        var effectiveWorkingDirectory =
            !string.IsNullOrWhiteSpace(workingDirectoryOverride) ? workingDirectoryOverride
            : string.IsNullOrWhiteSpace(workingDirectory) ? null
            : workingDirectory;

        // Reuse the same allow-list expansion the FunctionRegistry-side wiring uses (Callsites A/B),
        // so the CLI's dynamic tool-bridge policy engine never rejects a tool the registry actually
        // advertises (e.g. Workspace Agent's EnabledBuiltInTools=["web_search"] must expand to
        // include the renamed "WebSearch"/"WebFetch" function tools, not just the literal built-in
        // name).
        var enabledTools = WebToolRegistrationPolicy.ResolveEnabledTools(mode.EnabledTools, mode.EnabledBuiltInTools);
        if (additionalEnabledTools is { Count: > 0 } && enabledTools is not null)
            enabledTools = [.. enabledTools, .. additionalEnabledTools];

        var copilotOptions = new CopilotSdkOptions
        {
            CopilotCliPath = copilotCliPath,
            CopilotCliMinVersion = copilotCliMinVersion,
            Model = model,
            ApiKey = string.IsNullOrWhiteSpace(effectiveApiKey) ? null : effectiveApiKey,
            BaseUrl = string.IsNullOrWhiteSpace(effectiveBaseUrl) ? null : effectiveBaseUrl,
            WorkingDirectory = effectiveWorkingDirectory,
            McpServers = extraMcpServers ?? ImmutableDictionary<string, McpServerConfig>.Empty,
            EnableRpcTrace = enableRpcTrace,
            RpcTraceFilePath = traceFilePath,
            CopilotSessionId = sessionId,
            ModelAllowlistProbeEnabled = effectiveModelAllowlistProbeEnabled,
            DefaultPermissionDecision = defaultPermissionDecision,
            ToolBridgeMode = CopilotToolBridgeMode.Dynamic,
            Provider = "copilot",
            ProviderMode = "copilot",
        };

        return new CopilotAgentLoop(
            copilotOptions,
            functionRegistry,
            enabledTools,
            threadId,
            systemPrompt: ComposeCliProviderSystemPrompt(conversationStore, threadId, mode.SystemPrompt, loggerFactory),
            defaultOptions: new GenerateReplyOptions
            {
                ModelId = GetModelIdForProvider("copilot"),
                RequestResponseDumpFileName = requestResponseDumpFileName,
                PromptCaching = PromptCachingMode.Auto,
            },
            store: conversationStore,
            logger: loggerFactory.CreateLogger<CopilotAgentLoop>(),
            loggerFactory: loggerFactory,
            clientFactory: clientFactory,
            persistRunLedger: true,
            lifecycleServices: lifecycleServices
        );
    }

    /// <summary>
    ///     Builds MCP server configuration for the LlmQuery book search endpoint.
    ///     Used by the medical knowledge mode to expose textbook search tools.
    /// </summary>
    private static Dictionary<string, McpServerConfig> BuildLlmQueryMcpServers(
        string conversationId,
        string? baseUrl,
        string? examType
    )
    {
        if (string.IsNullOrEmpty(baseUrl))
        {
            return [];
        }

        var headers = new Dictionary<string, string>
        {
            ["X-Exam-Type"] = examType ?? "NeetPG",
            ["X-Session-Id"] = conversationId,
        };

        return new Dictionary<string, McpServerConfig>
        {
            ["books"] = McpServerConfig.CreateHttp($"{baseUrl}/mcp/query", headers: headers),
        };
    }

    /// <summary>
    ///     Connects to the LlmQuery book search MCP server and adds its tools to the FunctionRegistry.
    ///     Used by Anthropic/OpenAI providers which route tool calls through the middleware pipeline.
    ///     Returns the created McpClient instances for proper disposal by the caller.
    /// </summary>
    private static (FunctionRegistry Registry, List<McpClient> McpClients) ConnectLlmQueryMcpClients(
        FunctionRegistry registry,
        string threadId,
        string baseUrl,
        string? examType,
        ILoggerFactory loggerFactory,
        McpClient? existingClient = null
    )
    {
        var createdClients = new List<McpClient>();
        var logger = loggerFactory.CreateLogger<Program>();
        try
        {
            McpClient booksClient;
            if (existingClient is not null)
            {
                // A live client from the configuration being switched away from: register its tools on
                // the new registry without a second connection, so the handlers a child captured earlier
                // and the ones this registry hands out share one session.
                booksClient = existingClient;
            }
            else
            {
                var headers = new Dictionary<string, string>
                {
                    ["X-Exam-Type"] = examType ?? "NeetPG",
                    ["X-Session-Id"] = threadId,
                };

                var booksTransport = new HttpClientTransport(
                    new HttpClientTransportOptions
                    {
                        Name = "books",
                        Endpoint = new Uri($"{baseUrl}/mcp/query"),
                        AdditionalHeaders = headers,
                    }
                );

                // Sync-over-async: acceptable in sample app (no SynchronizationContext)
                booksClient = McpClient.CreateAsync(booksTransport).GetAwaiter().GetResult();
            }

            createdClients.Add(booksClient);

            var mcpClients = new Dictionary<string, McpClient> { ["books"] = booksClient };

            _ = registry.AddMcpClientsAsync(mcpClients, "LlmQuery").GetAwaiter().GetResult();

            logger.LogInformation(
                "{Verb} LlmQuery book search MCP server for thread {ThreadId}",
                existingClient is null ? "Connected to" : "Reused the connection to",
                threadId
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to connect to LlmQuery MCP server at {BaseUrl} — continuing without MCP tools",
                baseUrl
            );
        }

        return (registry, createdClients);
    }

    /// <summary>
    ///     Stamps the sandbox gateway's per-app auth headers (issue #153 / ADR 0029) onto an MCP
    ///     transport header dictionary. Thin wrapper over <see cref="SandboxCredential.StampHeaders(IDictionary{string,string})"/>
    ///     — the single home for the "stamp id, conditionally stamp key" rule — kept so the two MCP
    ///     dictionary call sites read clearly.
    /// </summary>
    private static void AddSandboxAuthHeaders(IDictionary<string, string> headers, SandboxCredential cred) =>
        cred.StampHeaders(headers);

    /// <summary>
    ///     Scopes a workflow tool provider to the workflow tools the mode selected.
    /// </summary>
    /// <remarks>
    ///     Both workflow families - authoring and launch - are filtered by the SAME list, because the
    ///     Modes editor offers them as one <c>workflow</c> group and a mode's stored selection cannot
    ///     tell them apart. A null allow-list (a <c>workflow:*</c> selection, or a legacy mode that
    ///     predates capability selection) passes the family through untouched.
    /// </remarks>
    internal static IFunctionProvider ScopeWorkflowProvider(IFunctionProvider provider, ModeCapabilities caps) =>
        AllowListedFunctionProvider.Wrap(provider, caps.WorkflowToolAllowList);

    /// <summary>
    ///     Filters the per-conversation function registry (sample demo tools + the shared
    ///     <c>TaskManager</c> todo-board family) down to the tools a mode enables.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Null <paramref name="enabledTools" /> means "everything" (the Default mode's contract);
    ///         an explicit list keeps exactly the named tools.
    ///     </para>
    ///     <para>
    ///         History, because it names why the task family is enumerated in Prompts.yaml: Workspace
    ///         Agent HAD the task tools from PR #102 (<c>6d438b60</c>, 2026-06-23) via an explicit
    ///         <c>else if (isWorkspaceMode)</c> grant that deliberately bypassed the mode's empty
    ///         allow-list. PR #450 (<c>c33d6535</c>, 2026-08-26) deleted that block when it replaced
    ///         id-based branching with <c>ModeCapabilities.Resolve(...)</c> and put nothing back for
    ///         TaskManager — a regression, not a stale config. The capability model has no wildcard
    ///         for bare-id groups (<c>ToolGroups.Qualified</c> covers only sandbox/subagents/workflow),
    ///         so the restored grant must enumerate the family by name in <c>enabledTools</c>, and
    ///         <c>ProgramModeToolNarrowingTests</c> pins that list against the live TaskManager
    ///         enumeration.
    ///     </para>
    /// </remarks>
    internal static FunctionRegistry BuildModeFilteredRegistry(
        FunctionRegistry conversationRegistry,
        IReadOnlyList<string>? enabledTools
    )
    {
        var (allContracts, allHandlers) = conversationRegistry.Build();
        var enabledToolSet = enabledTools?.ToHashSet(StringComparer.Ordinal);
        var filteredRegistry = new FunctionRegistry();
        foreach (var contract in allContracts)
        {
            if (
                allHandlers.TryGetValue(contract.Name, out var handler)
                && (enabledToolSet == null || enabledToolSet.Contains(contract.Name))
            )
            {
                _ = filteredRegistry.AddFunction(contract, handler, "SampleTools");
            }
        }

        return filteredRegistry;
    }

    /// <summary>
    ///     Excludes the workflow launch + authoring tool families from sub-agent inheritance, so a
    ///     spawned sub-agent can't launch a nested workflow or mutate the parent's runtime out from
    ///     under it. Unions with any exclusions the host already set rather than replacing them.
    /// </summary>
    /// <remarks>
    ///     ONLY the workflow families belong here. The TaskManager todo-board tools must stay
    ///     inheritable: every child's task tools close over the parent conversation's one
    ///     <c>TaskManager</c>, which is how sub-agents and the parent coordinate on the shared board.
    /// </remarks>
    internal static SubAgentOptions AddWorkflowNonInheritedTools(SubAgentOptions options) =>
        options with
        {
            NonInheritedToolNames =
            [
                .. options.NonInheritedToolNames ?? [],
                .. StartWorkflowToolProvider.ToolNames,
                .. WorkflowToolProvider.AllToolNames,
            ],
        };

    /// <summary>
    ///     Builds the SPA target for the Development-only root redirect, carrying the request's query
    ///     string through so a deep link like <c>/?threadId=X</c> still selects its thread after the
    ///     hop to <c>/dist/index.html</c>.
    /// </summary>
    internal static string BuildSpaRedirectTarget(QueryString query) => $"/dist/index.html{query}";

    /// <summary>
    ///     Narrows a conversation's delegation surface to the sub-agent tools its mode selected.
    /// </summary>
    /// <remarks>
    ///     A null allow-list (a <c>subagents:*</c> selection, or a legacy mode) leaves the whole shape
    ///     intact. This governs what the PARENT is handed, which is a different question from
    ///     <see cref="SubAgentOptions.NonInheritedToolNames" /> - that one governs the children.
    /// </remarks>
    internal static SubAgentOptions? ApplySubAgentToolNarrowing(SubAgentOptions? options, ModeCapabilities caps) =>
        options is null ? null
        : !caps.SubAgents ? options with { ExposedToolNames = new HashSet<string>(StringComparer.Ordinal) }
        : caps.SubAgentToolAllowList is { } allowList ? options with { ExposedToolNames = allowList }
        : options;

    /// <summary>
    ///     Builds the system-prompt suffix that tells a sandbox-backed agent where its workspace is and
    ///     which workspace tools it has.
    /// </summary>
    /// <remarks>
    ///     The tool names here are load-bearing, not decoration: a model told it has
    ///     Read/Write/Edit/Glob/Grep will confidently call them, so a mode that selected only
    ///     <c>sandbox:Read</c> must not be handed Workspace Agent's text. Derived from the mode's own
    ///     allow-list so a narrowed copy gets a narrowed promise. The names are the BARE tool names the
    ///     model sees; the <c>sandbox:</c> selection prefix never appears here.
    /// </remarks>
    /// <param name="hostPath">Absolute host path of the mounted workspace directory.</param>
    /// <param name="sandboxToolAllowList">
    ///     The mode's sandbox allow-list, or <c>null</c> when it took the whole gateway surface.
    /// </param>
    internal static string BuildWorkspaceSuffix(string hostPath, IReadOnlySet<string>? sandboxToolAllowList)
    {
        var prefix = "\n\nYour workspace directory is: " + hostPath;

        // Whole-surface modes keep the long-standing wording verbatim; it names the tools the gateway
        // has always provided and is what the Workspace Agent prompts were written against.
        if (sandboxToolAllowList is null)
        {
            return prefix
                + "\nUse this absolute path as the base for the file tools (Read, Write, Edit, Glob, Grep). "
                + "The shell tools (Bash, PowerShell) already start in this directory.";
        }

        if (sandboxToolAllowList.Count == 0)
        {
            return prefix + "\nNo workspace file or shell tools are available in this mode.";
        }

        var names = sandboxToolAllowList.OrderBy(n => n, StringComparer.Ordinal).ToList();
        var toolList =
            names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

        return prefix
            + "\nUse this absolute path as the base for the workspace tools available to you: "
            + toolList
            + ". No other file or shell tools exist in this mode - do not attempt to use any.";
    }

    /// <summary>
    ///     Appends a workspace suffix (from <see cref="BuildWorkspaceSuffix" />, optionally with a
    ///     context-discovery suffix folded in) onto a mode's system prompt, returning the sandbox-backed
    ///     copy the agent factory actually runs with.
    /// </summary>
    /// <remarks>
    ///     Extracted PR #660 F-002: this one-line concatenation is the agent factory's own composition
    ///     glue - the thing a recombination test of <c>PrependCurrentDate</c> + <c>BuildWorkspaceSuffix</c>
    ///     alone does NOT exercise. Naming a real seam here lets a test call the production code path
    ///     directly instead of re-implementing it.
    /// </remarks>
    /// <param name="mode">The date-augmented profile about to receive a sandbox session.</param>
    /// <param name="wsSuffix">The workspace (and optional context-discovery) suffix to append.</param>
    internal static AgentProfile ApplyWorkspaceSuffix(AgentProfile mode, string wsSuffix) =>
        mode with
        {
            SystemPrompt = mode.SystemPrompt + wsSuffix,
        };

    /// <summary>
    ///     Builds a single-entry MCP server configuration for an HTTP endpoint.
    ///     Used by CLI-driven providers (e.g. Copilot) which advertise MCP servers to the CLI
    ///     rather than routing tool calls through the middleware pipeline.
    /// </summary>
    private static Dictionary<string, McpServerConfig> BuildHttpMcpServer(
        string name,
        string endpoint,
        IReadOnlyDictionary<string, string> headers
    )
    {
        return new Dictionary<string, McpServerConfig>
        {
            [name] = McpServerConfig.CreateHttp(endpoint, headers: headers),
        };
    }

    /// <summary>
    ///     Keyed-DI slot for a caller-supplied <see cref="HttpMessageHandler"/> that
    ///     <see cref="ConnectHttpMcpClient"/>/<see cref="ConnectFilteredHttpMcpClient"/> use for the
    ///     "sandbox" MCP transport instead of letting the MCP SDK open its own real socket. Production
    ///     never registers this key, so <c>sp.GetKeyedService&lt;HttpMessageHandler&gt;(...)</c> resolves
    ///     to null and behavior is byte-identical to before this seam existed. Tests register an
    ///     in-memory (e.g. <c>TestServer</c>-backed) handler under this key to reach a real, spec-compliant
    ///     MCP endpoint without a real TCP connection — see
    ///     <c>SystemPromptCompositionTests.SandboxCapableModeCopy_StillReceivesTheWorkspaceSuffix_ThroughTheRealAgentFactory</c>.
    /// </summary>
    internal const string SandboxMcpTransportHandlerKey = "sandbox-mcp-transport";

    /// <summary>
    ///     Keyed-DI slot for the <see cref="HttpMessageHandler"/> the plugin MCP servers (SC7,
    ///     <see cref="RemoteMcpConnector"/>) are reached through. Production never registers it: each server gets
    ///     its own socket handler with no redirects. Tests put an in-memory MCP server behind it.
    /// </summary>
    internal const string RemoteMcpTransportHandlerKey = "remote-mcp-transport";

    /// <summary>Optional test client for the Copilot factory; absent in production.</summary>
    internal const string CopilotSdkClientFactoryKey = "copilot-sdk-client-factory";

    /// <summary>
    ///     Connects to an HTTP MCP server and adds its tools to the FunctionRegistry.
    ///     Used by middleware-pipeline providers (Anthropic/OpenAI) which route tool calls through
    ///     the registry. Returns the created McpClient instances for proper disposal by the caller.
    ///     On failure the warning is logged and an empty list is returned so the agent still runs
    ///     (without the MCP tools), mirroring <see cref="ConnectLlmQueryMcpClients"/>.
    /// </summary>
    /// <param name="registry">The FunctionRegistry to add discovered tools to.</param>
    /// <param name="name">The MCP server's logical name (used for prefixing/logging).</param>
    /// <param name="endpoint">The MCP server's HTTP endpoint URL.</param>
    /// <param name="headers">Additional headers to send on every request to the endpoint.</param>
    /// <param name="loggerFactory">Used to log connection success/failure.</param>
    /// <param name="omitServerPrefix">When true, tool names are not prefixed with the server name.</param>
    /// <param name="handlerDecorator">Optional wrapper applied to each discovered tool's handler.</param>
    /// <param name="transportHandler">
    ///     Optional test seam (see <see cref="SandboxMcpTransportHandlerKey"/>): when supplied, the MCP
    ///     transport sends over this handler instead of opening its own real <see cref="HttpClient"/>.
    ///     Null in every production call.
    /// </param>
    /// <param name="existingClient">
    ///     A live client from the configuration being switched away from (the pool's reuse protocol,
    ///     see <see cref="ReusedResource{T}"/>). Registered from as is — no second connection — so the
    ///     handlers a child captured earlier and the ones registered here share one session.
    /// </param>
    /// <param name="namedHandlerDecorator">Optional conversation-specific wrapper using the discovered tool contract.</param>
    private static List<McpClient> ConnectHttpMcpClient(
        FunctionRegistry registry,
        string name,
        string endpoint,
        IReadOnlyDictionary<string, string> headers,
        ILoggerFactory loggerFactory,
        bool omitServerPrefix = false,
        Func<ToolHandler, ToolHandler>? handlerDecorator = null,
        HttpMessageHandler? transportHandler = null,
        McpClient? existingClient = null,
        Func<FunctionContract, ToolHandler, ToolHandler>? namedHandlerDecorator = null
    )
    {
        var createdClients = new List<McpClient>();
        var logger = loggerFactory.CreateLogger<Program>();
        try
        {
            // An existing client (the configuration being switched away from) is registered from as
            // is: one session serves the handlers a child captured earlier and the ones registered here.
            var client = existingClient ?? OpenHttpMcpClient(name, endpoint, headers, transportHandler);
            createdClients.Add(client);

            var mcpClients = new Dictionary<string, McpClient> { [name] = client };
            if (handlerDecorator is null && namedHandlerDecorator is null)
            {
                _ = registry
                    .AddMcpClientsAsync(mcpClients, name, omitServerPrefix: omitServerPrefix)
                    .GetAwaiter()
                    .GetResult();
            }
            else
            {
                // Register the MCP tools into a scratch registry first so each tool handler can be
                // wrapped (e.g. the sandbox container-health guard) before it reaches the agent. The
                // wrapped tools are then exposed on the target registry as explicit functions; the
                // scratch registry has no other provider for `name`, so there is nothing to conflict
                // with. The McpClient stays owned by the caller (returned for disposal), so the
                // wrapped handlers keep working.
                var scratch = new FunctionRegistry();
                _ = scratch
                    .AddMcpClientsAsync(mcpClients, name, omitServerPrefix: omitServerPrefix)
                    .GetAwaiter()
                    .GetResult();
                var (contracts, handlers) = scratch.Build();
                foreach (var contract in contracts)
                {
                    if (handlers.TryGetValue(contract.Name, out var handler))
                    {
                        var wrapped = namedHandlerDecorator?.Invoke(contract, handler) ?? handler;
                        _ = registry.AddFunction(contract, handlerDecorator?.Invoke(wrapped) ?? wrapped, name);
                    }
                }
            }

            logger.LogInformation(
                "{Verb} MCP server '{Name}' at {Endpoint}",
                existingClient is null ? "Connected to" : "Reused the connection to",
                name,
                endpoint
            );
        }
        catch (Exception ex)
        {
            if (namedHandlerDecorator is not null)
            {
                // Explicit cwd is a contract, not an optional tool connection. Never build a model
                // agent with missing/partially decorated sandbox tools after a registration failure.
                if (existingClient is null)
                {
                    foreach (var client in createdClients)
                    {
                        client.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                }
                throw;
            }
            logger.LogWarning(
                ex,
                "Failed to connect to MCP server '{Name}' at {Endpoint} — continuing without its tools",
                name,
                endpoint
            );
        }

        return createdClients;
    }

    /// <summary>Opens a streamable-HTTP MCP client; the shared half of the two connectors above and below.</summary>
    private static McpClient OpenHttpMcpClient(
        string name,
        string endpoint,
        IReadOnlyDictionary<string, string> headers,
        HttpMessageHandler? transportHandler,
        Func<string?>? agentIdResolver = null
    )
    {
        var transportOptions = new HttpClientTransportOptions
        {
            Name = name,
            Endpoint = new Uri(endpoint),
            // AdditionalHeaders is IDictionary; copy the read-only input into a mutable map.
            AdditionalHeaders = new Dictionary<string, string>(headers),
        };

        // transportHandler is null in every production path (see SandboxMcpTransportHandlerKey) —
        // the SDK opens its own real HttpClient exactly as before this seam existed. A sandbox client
        // also gets the per-request X-Sbx-Agent-ID stamp (SandboxAgentIdHandler) in front of whichever
        // handler sends; the borrowed test handler is never disposed with the client.
        HttpMessageHandler? sendHandler = transportHandler;
        var disposeHandler = false;
        if (agentIdResolver is not null)
        {
            disposeHandler = transportHandler is null;
            sendHandler = new SandboxAgentIdHandler(agentIdResolver)
            {
                // No auto-redirect: the app key rides in AdditionalHeaders, which a redirect would replay to
                // another origin (same rule as GatewayHttpClient).
                InnerHandler = transportHandler ?? new SocketsHttpHandler { AllowAutoRedirect = false },
            };
        }

        var transport = sendHandler is null
            ? new HttpClientTransport(transportOptions)
            : new HttpClientTransport(
                transportOptions,
                new HttpClient(sendHandler, disposeHandler),
                loggerFactory: null,
                ownsHttpClient: true
            );

        // Sync-over-async: acceptable in sample app (no SynchronizationContext)
        return McpClient.CreateAsync(transport).GetAwaiter().GetResult();
    }

    /// <summary>
    ///     Connects to an HTTP MCP server and exposes workspace tools selected by <paramref name="toolNames"/>,
    ///     on <paramref name="registry"/> — used by Workflow Author mode to give the model a narrow
    ///     Read/Grep/Skill slice of the sandbox instead of its full tool surface. Mirrors
    ///     <see cref="ConnectHttpMcpClient"/>'s <c>handlerDecorator is not null</c> branch (the only one
    ///     that enumerates contracts) plus a name filter; unlike that method this always requires a
    ///     decorator, since every caller of this helper wants the same container-health wrapping
    ///     Workspace Agent mode gets. On failure the warning is logged and an empty list is returned so
    ///     the agent still runs (without the MCP tools), mirroring <see cref="ConnectHttpMcpClient"/>.
    /// </summary>
    /// <param name="registry">The FunctionRegistry to add the filtered tool(s) to.</param>
    /// <param name="name">The MCP server's logical name (used for prefixing/logging).</param>
    /// <param name="endpoint">The MCP server's HTTP endpoint URL.</param>
    /// <param name="headers">Additional headers to send on every request to the endpoint.</param>
    /// <param name="loggerFactory">Used to log connection success/failure.</param>
    /// <param name="toolNames">The subset of discovered tool names to expose on <paramref name="registry"/>.</param>
    /// <param name="omitServerPrefix">When true, tool names are not prefixed with the server name.</param>
    /// <param name="handlerDecorator">Wrapper applied to each exposed tool's handler.</param>
    /// <param name="transportHandler">
    ///     Optional test seam (see <see cref="SandboxMcpTransportHandlerKey"/>): when supplied, the MCP
    ///     transport sends over this handler instead of opening its own real <see cref="HttpClient"/>.
    ///     Null in every production call.
    /// </param>
    /// <param name="existingClient">
    ///     A live client from the configuration being switched away from (the pool's reuse protocol,
    ///     see <see cref="ReusedResource{T}"/>). Registered from as is — no second connection — so the
    ///     handlers a child captured earlier and the ones registered here share one session.
    /// </param>
    /// <param name="namedHandlerDecorator">Optional conversation-specific wrapper using the discovered tool contract.</param>
    /// <param name="agentIdResolver">
    ///     Sandbox clients only: evaluated per request to stamp <c>X-Sbx-Agent-ID</c> (see
    ///     <see cref="SandboxAgentIdHandler"/>); null omits the handler entirely.
    /// </param>
    /// <param name="contractSink">
    ///     Offered each selected tool with its final (decorated) handler before registration; a tool it takes
    ///     (returns true) is not added to <paramref name="registry"/>. Null registers every selected tool.
    /// </param>
    /// <param name="emptyListing">
    ///     When set, a server that lists no tools at all (before any filtering) throws this exception instead of
    ///     registering none. A failed <c>tools/list</c> reads the same: <c>McpClientFunctionProvider</c>
    ///     logs the failure and lists nothing. Null keeps the empty registration.
    /// </param>
    private static List<McpClient> ConnectFilteredHttpMcpClient(
        FunctionRegistry registry,
        string name,
        string endpoint,
        IReadOnlyDictionary<string, string> headers,
        ILoggerFactory loggerFactory,
        IReadOnlySet<string>? toolNames,
        bool omitServerPrefix,
        Func<ToolHandler, ToolHandler> handlerDecorator,
        HttpMessageHandler? transportHandler = null,
        McpClient? existingClient = null,
        Func<FunctionContract, ToolHandler, ToolHandler>? namedHandlerDecorator = null,
        Func<string?>? agentIdResolver = null,
        Func<FunctionContract, ToolHandler, bool>? contractSink = null,
        Func<Exception>? emptyListing = null
    )
    {
        var createdClients = new List<McpClient>();
        var logger = loggerFactory.CreateLogger<Program>();
        Exception? emptyListingFailure = null;
        try
        {
            // See ConnectHttpMcpClient: an existing client is registered from, not reconnected.
            var client =
                existingClient ?? OpenHttpMcpClient(name, endpoint, headers, transportHandler, agentIdResolver);
            createdClients.Add(client);

            var mcpClients = new Dictionary<string, McpClient> { [name] = client };
            var scratch = new FunctionRegistry();
            _ = scratch
                .AddMcpClientsAsync(
                    mcpClients,
                    name,
                    loggerFactory.CreateLogger<AchieveAi.LmDotnetTools.McpMiddleware.McpClientFunctionProvider>(),
                    omitServerPrefix: omitServerPrefix
                )
                .GetAwaiter()
                .GetResult();
            var (contracts, handlers) = scratch.Build();
            if (emptyListing is not null && !contracts.Any())
            {
                emptyListingFailure = emptyListing();
                throw emptyListingFailure;
            }

            var selectedCount = 0;
            foreach (var contract in contracts)
            {
                if (
                    contract.Name != "Browser"
                    && (toolNames is null || toolNames.Contains(contract.Name))
                    && handlers.TryGetValue(contract.Name, out var handler)
                )
                {
                    var wrapped = handlerDecorator(namedHandlerDecorator?.Invoke(contract, handler) ?? handler);
                    selectedCount++;
                    // A sink that takes a tool serves it itself; everything else registers as always.
                    if (contractSink?.Invoke(contract, wrapped) != true)
                    {
                        _ = registry.AddFunction(contract, wrapped, name);
                    }
                }
            }

            logger.LogInformation(
                "{Verb} MCP server '{Name}' at {Endpoint}: {ListedCount} tools listed, {SelectedCount} selected by "
                    + "{ToolNames}",
                existingClient is null ? "Connected to" : "Reused the connection to",
                name,
                endpoint,
                contracts.Count(),
                selectedCount,
                toolNames is null ? "all workspace tools except Browser" : string.Join(", ", toolNames)
            );
        }
        catch (Exception ex)
        {
            if (namedHandlerDecorator is not null || ReferenceEquals(ex, emptyListingFailure))
            {
                // Explicit cwd is a contract, not an optional tool connection. Never build a model
                // agent with missing/partially decorated sandbox tools after a registration failure,
                // nor with none at all when the caller asked for a refusal on an empty listing.
                if (existingClient is null)
                {
                    foreach (var client in createdClients)
                    {
                        client.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                }
                throw;
            }
            logger.LogWarning(
                ex,
                "Failed to connect to MCP server '{Name}' at {Endpoint} — continuing without its tools",
                name,
                endpoint
            );
        }

        return createdClients;
    }

    /// <summary>
    ///     Lists the sandbox MCP server's tools again through <paramref name="client"/> and returns
    ///     <paramref name="toolName"/>'s contract, converted exactly as <see cref="ConnectFilteredHttpMcpClient"/>
    ///     converts it at build time (so unchanged text gives identical bytes); null when the server lists no such tool.
    /// </summary>
    private static async Task<FunctionContract?> ListSandboxToolAsync(
        McpClient? client,
        string toolName,
        CancellationToken ct
    )
    {
        var connected =
            client ?? throw new InvalidOperationException("This build has no sandbox MCP client to list tools with.");
        var scratch = new FunctionRegistry();
        _ = await scratch
            .AddMcpClientsAsync(
                new Dictionary<string, McpClient> { ["sandbox"] = connected },
                "sandbox",
                cancellationToken: ct,
                omitServerPrefix: true
            )
            .ConfigureAwait(false);
        return scratch.BuildContracts().FirstOrDefault(c => c.Name == toolName);
    }

    /// <summary>
    /// A mode's <c>tiers</c> block as <see cref="CapabilityTiers"/> settings; absent lists are empty. The workspace's
    /// tiers extend the root's <c>loaded</c> and <c>pinned</c> (mode first, ordinal-distinct). They never switch tiers
    /// on: an untiered mode never reaches here.
    /// </summary>
    private static TierSettings ToTierSettings(ModeTiers tiers, WorkspaceTiers? workspace)
    {
        var settings = new TierSettings(
            WithWorkspace(tiers.Loaded, workspace?.Loaded),
            WithWorkspace(tiers.Pinned, workspace?.Pinned),
            tiers.SubAgent?.Loaded ?? [],
            tiers.SubAgent?.Pinned ?? [],
            AgentCap: tiers.Caps?.Agent,
            ToolCap: tiers.Caps?.Tool
        );
        return tiers.Caps?.Skill is { } skillCap ? settings with { SkillCap = skillCap } : settings;

        // No workspace list keeps the mode's list exactly as configured.
        static IReadOnlyList<string> WithWorkspace(IReadOnlyList<string>? mode, IReadOnlyList<string>? workspace) =>
            workspace is null ? mode ?? [] : [.. (mode ?? []).Concat(workspace).Distinct(StringComparer.Ordinal)];
    }

    private static SandboxClient CreateBrowserGatewayClient(string gatewayUrl, SandboxCredential credential) =>
        new(
            new SandboxClientOptions(
                new Uri(gatewayUrl),
                credential.AppId,
                credential.AppKey,
                executionTimeout: TimeSpan.FromMinutes(2),
                transportTimeout: TimeSpan.FromMinutes(2)
            )
        );

    /// <summary>
    ///     Builds query parameter string for LlmQuery MCP endpoints (used by Codex which doesn't support HTTP headers).
    /// </summary>
    private static string BuildLlmQueryParams(string conversationId, string examType)
    {
        return $"X-Exam-Type={Uri.EscapeDataString(examType)}&X-Session-Id={Uri.EscapeDataString(conversationId)}";
    }

    /// <summary>
    ///     Finds the .env file to load. Checks the <c>LMSTREAMING_ENV_FILE</c> environment variable
    ///     first: when set to a path that exists, that path wins outright (no walk-up). When set but
    ///     the path does not exist, the override is ignored (never trusted blindly) and resolution
    ///     falls through to the same ancestor walk-up as when no override is set at all -- but it
    ///     says so on stderr first, because a silently-ignored override is indistinguishable from a
    ///     working one until a provider call fails with an unrelated-looking auth error.
    /// </summary>
    internal static string? FindEnvFile()
    {
        var overridePath = Environment.GetEnvironmentVariable("LMSTREAMING_ENV_FILE");
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            if (File.Exists(overridePath))
            {
                return overridePath;
            }

            // Console.Error, deliberately not a logger: this runs during host construction, before
            // Serilog is configured, so anything written through ILogger here goes nowhere.
            Console.Error.WriteLine(
                $"[warn] LMSTREAMING_ENV_FILE is set to '{overridePath}', but no file exists there. "
                    + "Ignoring the override and searching ancestor directories for .env / .env.test instead. "
                    + "Provider credentials configured in that file will NOT be loaded."
            );
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var envPath = Path.Combine(dir.FullName, ".env");
            if (File.Exists(envPath))
            {
                return envPath;
            }

            var envTestPath = Path.Combine(dir.FullName, ".env.test");
            if (File.Exists(envTestPath))
            {
                return envTestPath;
            }

            if (
                dir.GetFiles("*.sln").Length > 0
                || dir.GetDirectories(".git").Length > 0
                || File.Exists(Path.Combine(dir.FullName, ".git"))
            )
            {
                break;
            }

            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>
    ///     Gives the built-in default workspace a real directory leaf when the config names none.
    ///     <para>
    ///     The gateway rejects an empty <c>workspace</c> path with a 400 (per-app workspace roots).
    ///     Without <c>SandboxGateway:Workspace</c> or <c>WorkspacePath</c>, the default workspace
    ///     resolved to an empty leaf, so every create for it failed: chats in that workspace and the
    ///     tool-catalog probe, which asks for a bare <see cref="SandboxSessionRegistry.DefaultWorkspaceId"/>
    ///     ref and so never reads the workspace store. Setting the leaf on the options fixes both,
    ///     because every path resolves its leaf from them. A configured leaf is left alone.
    ///     </para>
    /// </summary>
    internal static SandboxGatewayOptions DefaultWorkspaceLeafWhenUnset(SandboxGatewayOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ResolveWorkspace().Leaf))
        {
            options.Workspace = SandboxSessionRegistry.DefaultWorkspaceId;
        }

        return options;
    }

    /// <summary>
    ///     Builds the sandbox <see cref="WorkspaceRef"/> for a workspace, mapping every persisted
    ///     field the gateway needs at create time — directory, marketplaces and plugin selection.
    ///     <para>
    ///     This exists as ONE function on purpose. The same mapping is needed at two points that are
    ///     far apart in this file: the first create for a new conversation, and the reload callback
    ///     that rebuilds the ref when a session has to be recreated after a gateway 404. While those
    ///     were two independent expressions they drifted — the first-create copy omitted the plugin
    ///     selection entirely, so a fresh conversation opened with the gateway's legacy "load every
    ///     plugin" default and only picked up the workspace's real selection if its session happened
    ///     to be recreated later. Adding a field to <see cref="WorkspaceRef"/> must now touch one
    ///     place, and both paths get it.
    ///     </para>
    ///     <para>
    ///     <paramref name="workspace"/> is nullable because the first-create path resolves an id that
    ///     may have no stored workspace (the implicit "default"). That case yields a bare ref, which
    ///     is exactly the pre-existing behaviour: every optional field falls back to its own default.
    ///     </para>
    ///     <para>
    ///     <see cref="WorkspaceRef.Env"/> carries the WORKSPACE layer only, which is all this function
    ///     can see. The first-create path overwrites it moments later with the fully merged map; the
    ///     reload callback cannot, so the workspace layer is what a recreated session is born with and
    ///     the mode/provision layers are topped up by the <c>EnsureSessionEnvAsync</c> call that
    ///     follows. Omitting it here left a gateway-404 replacement with NO env at all until some
    ///     later edit happened to PATCH it — every variable the user set silently absent for the rest
    ///     of the conversation.
    ///     </para>
    /// </summary>
    internal static WorkspaceRef BuildWorkspaceRef(
        string workspaceId,
        LmStreaming.Sample.Models.Workspace? workspace
    ) =>
        new(
            workspaceId,
            workspace?.DirectoryRelPath,
            workspace?.Marketplaces,
            ToSandboxPluginRefs(workspace?.PluginSelection),
            workspace?.Env,
            workspace?.Image,
            workspace?.WorkingDir
        );

    /// <summary>
    ///     Maps the app's persisted <see cref="LmStreaming.Sample.Models.PluginRef"/> list to the
    ///     Sandbox SDK's plugin refs for a sandbox-create request.
    ///     <para>
    ///     The null/empty distinction is load-bearing and must survive this mapping:
    ///     <see langword="null"/> means "no explicit selection" — the gateway applies its legacy
    ///     "load every plugin" default — while an empty list is a deliberate "load none". Collapsing
    ///     null to an empty list here would silently disable every plugin for every workspace that
    ///     has never used the picker.
    ///     </para>
    /// </summary>
    private static IReadOnlyList<AchieveAi.LmDotnetTools.Sandbox.SandboxPluginRef>? ToSandboxPluginRefs(
        IReadOnlyList<LmStreaming.Sample.Models.PluginRef>? selection
    ) =>
        selection is null
            ? null
            : [.. selection.Select(p => new AchieveAi.LmDotnetTools.Sandbox.SandboxPluginRef(p.Marketplace, p.Plugin))];
}
