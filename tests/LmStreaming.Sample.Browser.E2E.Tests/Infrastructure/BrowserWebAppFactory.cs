using System.Net;
using System.Security.Cryptography.X509Certificates;
using AchieveAi.LmDotnetTools.GithubCopilotProvider.Models;
using AchieveAi.LmDotnetTools.LmTestUtils.Persistence;
using LmStreaming.Sample.Persistence;
using LmStreaming.Sample.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace LmStreaming.Sample.Browser.E2E.Tests.Infrastructure;

/// <summary>
/// Boots <c>LmStreaming.Sample</c> on a real Kestrel listener bound to <c>http://127.0.0.1:0</c>
/// so a Playwright-driven browser can navigate to the served SPA. Callers inject an
/// <see cref="ITestAgentBuilder"/> to wire a scripted SSE responder and optional sub-agent
/// templates.
/// </summary>
/// <remarks>
/// <para>
/// The sample's <c>Program.cs</c> uses the minimal-hosting <c>WebApplication.CreateBuilder</c>
/// pattern, so <see cref="WebApplicationFactory{TEntryPoint}"/> routes host creation through
/// its internal deferred-host-builder path. That path hard-casts <see cref="IServer"/> to
/// <see cref="TestServer"/> after <see cref="CreateHost"/> returns — which fails once we
/// swap Kestrel in. We therefore swallow the resulting <see cref="InvalidCastException"/>
/// exactly once inside <c>EnsureStarted</c>; the Kestrel host is already built and started
/// by then, and tests only need <see cref="ServerAddress"/>, not the base class's
/// <c>Server</c>/<c>Services</c> accessors.
/// </para>
/// <para>
/// Canonical pattern: see
/// <see href="https://github.com/martincostello/dotnet-minimal-api-integration-testing"/>.
/// </para>
/// </remarks>
public sealed class BrowserWebAppFactory : WebApplicationFactory<Program>
{
    private readonly string _providerMode;
    private readonly ITestAgentBuilder? _builder;
    private readonly string _conversationPath;
    private readonly string _conversationDbPath;
    private readonly int? _fixedPort;
    private readonly IMarketplaceCatalogClient? _catalogClient;
    private readonly ISandboxToolCatalogProbe? _sandboxToolCatalogProbe;
    private readonly HttpMessageHandler? _sandboxGatewayHandler;
    private readonly SandboxGatewayOptions? _sandboxOptions;
    private readonly IReadOnlyList<CopilotModelInfo>? _copilotModels;
    private readonly IReadOnlyDictionary<string, string?>? _settings;
    private readonly X509Certificate2? _httpsCertificate;
    private readonly string? _localTestSecret;
    private readonly int? _callbackPort;
    private IHost? _kestrelHost;
    private string? _serverAddress;

    /// <param name="providerMode">Provider-mode key: a scripted mode, a <c>*-mock</c> variant, or <c>anthropic</c> for opt-in manual testing with a real model.</param>
    /// <param name="builder">Scripted SSE agent builder (required for scripted modes; unused/null for <c>*-mock</c> and real-provider modes).</param>
    /// <param name="fixedPort">
    /// When set, Kestrel binds <c>http://127.0.0.1:{fixedPort}</c> instead of an ephemeral port.
    /// Needed when an external process (e.g. the sandbox gateway) must call back into this host at a
    /// URL known <em>before</em> the host starts — such as the auth webhook for a real <c>git clone</c>
    /// egress test. Defaults to <c>null</c> (ephemeral) for every other scenario.
    /// </param>
    /// <param name="catalogClient">
    /// Optional fake <see cref="IMarketplaceCatalogClient"/> for marketplace scenarios. When set it
    /// replaces the gateway-backed client so the catalog renders with no live gateway; left null for
    /// every other scenario (the real client stays registered and reports the gateway offline).
    /// </param>
    /// <param name="sandboxGatewayHandler">
    /// Optional in-process stand-in for the sandbox gateway HTTP API. When set, the gateway lifetime
    /// and <see cref="SandboxSessionRegistry"/> are rebuilt around it (and the workspace store is
    /// isolated to a temp dir) so a Workspace-Agent turn provisions a sandbox without a live gateway —
    /// letting the test capture the create-sandbox request. Left null for every other scenario.
    /// </param>
    /// <param name="sandboxOptions">
    /// Test <see cref="SandboxGatewayOptions"/> paired with <paramref name="sandboxGatewayHandler"/>
    /// (a temp <c>WorkspaceBasePath</c> and an inert <c>BaseUrl</c>). Capturing handlers also replace
    /// the MCP transport and return 503 immediately. Required when a handler is supplied; ignored otherwise.
    /// </param>
    /// <param name="copilotModels">
    /// Optional stub GitHub Copilot models. When set, the <see cref="ProviderRegistry"/> singleton is
    /// rebuilt from these entries with the Copilot token gate forced on (no real gh/Copilot login), so
    /// the discovered models render as <em>available</em> providers. Used by the provider-dropdown
    /// overflow regression to deterministically fill the selector. Left null for every other scenario
    /// (the real startup discovery applies, which yields nothing without a token).
    /// </param>
    /// <param name="settings">
    /// Optional host configuration overrides applied with <c>UseSetting</c>, for scenarios whose premise
    /// is a feature the sample ships switched OFF — <c>AgentCollaboration:Enabled</c> above all. Using
    /// configuration rather than a mock is deliberate: the browser must exercise the same wiring a real
    /// deployment turns on, not a stand-in for it. Left null for every other scenario.
    /// </param>
    /// <param name="httpsCertificate">Dedicated certificate for the opt-in local HTTPS browser scenario.</param>
    /// <param name="localTestSecret">Per-run browser cookie secret; valid only with the HTTPS test host.</param>
    /// <param name="callbackPort">Optional separate loopback HTTP listener for authenticated gateway callbacks in local HTTPS tests.</param>
    /// <param name="sandboxToolCatalogProbe">Optional per-scenario sandbox discovery stand-in; null keeps the real probe.</param>
    public BrowserWebAppFactory(
        string providerMode,
        ITestAgentBuilder? builder,
        int? fixedPort = null,
        IMarketplaceCatalogClient? catalogClient = null,
        HttpMessageHandler? sandboxGatewayHandler = null,
        SandboxGatewayOptions? sandboxOptions = null,
        IReadOnlyList<CopilotModelInfo>? copilotModels = null,
        IReadOnlyDictionary<string, string?>? settings = null,
        X509Certificate2? httpsCertificate = null,
        string? localTestSecret = null,
        int? callbackPort = null,
        ISandboxToolCatalogProbe? sandboxToolCatalogProbe = null
    )
    {
        if (
            callbackPort is not null
            && (httpsCertificate is null || callbackPort is <= 0 or > 65535 || callbackPort == fixedPort)
        )
        {
            throw new ArgumentException(
                "A callback port requires HTTPS and a separate valid port.",
                nameof(callbackPort)
            );
        }
        _callbackPort = callbackPort;
        // Scripted SSE modes ('test' / 'test-anthropic') drive a fake handler via ITestAgentBuilder.
        // 'claude-mock' (and other *-mock providers) drive the real CLI against the in-process
        // MockProviderHostLifetime that boots automatically at app startup; for those modes the
        // builder is unused and may be null.
        var isScriptedMode =
            string.Equals(providerMode, "test", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerMode, "test-anthropic", StringComparison.OrdinalIgnoreCase);
        var isMockHostMode =
            string.Equals(providerMode, "claude-mock", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerMode, "codex-mock", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerMode, "copilot-mock", StringComparison.OrdinalIgnoreCase);
        var isRealProviderMode = string.Equals(providerMode, "anthropic", StringComparison.OrdinalIgnoreCase);

        if (!isScriptedMode && !isMockHostMode && !isRealProviderMode)
        {
            throw new ArgumentException(
                $"providerMode must be 'test', 'test-anthropic', 'anthropic', or a *-mock variant; got '{providerMode}'",
                nameof(providerMode)
            );
        }

        if (isScriptedMode && builder is null)
        {
            throw new ArgumentNullException(nameof(builder), "Scripted provider modes require an ITestAgentBuilder.");
        }

        if (sandboxGatewayHandler is not null && sandboxOptions is null)
        {
            throw new ArgumentNullException(
                nameof(sandboxOptions),
                "A sandbox gateway handler requires test SandboxGatewayOptions (temp WorkspaceBasePath etc.)."
            );
        }

        if (
            (httpsCertificate is null) != (localTestSecret is null)
            || (httpsCertificate is not null && (fixedPort is null or < 1))
        )
        {
            throw new ArgumentException("Local HTTPS testing requires a certificate, secret, and fixed port together.");
        }

        _providerMode = providerMode;
        _builder = builder;
        _fixedPort = fixedPort;
        _catalogClient = catalogClient;
        _sandboxToolCatalogProbe = sandboxToolCatalogProbe;
        _sandboxGatewayHandler = sandboxGatewayHandler;
        _sandboxOptions = sandboxOptions;
        _copilotModels = copilotModels;
        _settings = settings;
        _httpsCertificate = httpsCertificate;
        _localTestSecret = localTestSecret;
        _conversationPath = Path.Combine(
            Path.GetTempPath(),
            "lm-streaming-browser-e2e",
            Guid.NewGuid().ToString("N"),
            "conversations"
        );
        // The sample now persists to a SQLite file (LmStreaming:ConversationDbPath). Keep it INSIDE the
        // per-test temp tree (a sibling of the former conversations/ dir) so the factory temp-dir cleanup
        // removes the .db plus its -wal/-shm sidecars and the parent-child index along with everything else.
        _conversationDbPath = Path.Combine(Path.GetDirectoryName(_conversationPath)!, "conversations.db");

        // Program.cs reads LM_PROVIDER_MODE at the top-level, well before any host-builder
        // callback fires. Set it here so the sample picks the right test-mode agent factory.
        // Tests run serialized (see AssemblyInfo.cs) because the var is process-global.
        Environment.SetEnvironmentVariable("LM_PROVIDER_MODE", _providerMode);
    }

    /// <summary>
    /// Returns the bound <c>http://127.0.0.1:{port}</c> address. Calling this starts the host
    /// if it has not been started yet.
    /// </summary>
    public string ServerAddress
    {
        get
        {
            EnsureStarted();
            return _serverAddress!;
        }
    }

    /// <summary>
    /// The running app's service provider. <see cref="WebApplicationFactory{TEntryPoint}.Services"/> is
    /// unusable here because it re-enters the base <c>EnsureServer</c>, which cannot cast Kestrel to
    /// <c>TestServer</c>; this exposes the host we actually started. Use it to reach a registered
    /// singleton (e.g. to arm a test seam on it) after the app is up.
    /// </summary>
    public IServiceProvider AppServices
    {
        get
        {
            EnsureStarted();
            return _kestrelHost!.Services;
        }
    }

    /// <summary>
    /// Absolute path to this factory's isolated SQLite conversation database
    /// (<c>LmStreaming:ConversationDbPath</c>). Exposed so a test can read the persisted rows directly
    /// and assert conversations are queryable by thread id. The file plus its <c>-wal</c>/<c>-shm</c>
    /// sidecars and the parent-child index live under the factory temp tree and are cleaned on dispose.
    /// </summary>
    public string ConversationDbPath => _conversationDbPath;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_httpsCertificate is null ? "Production" : "MiniAppLocalTest");
        if (_httpsCertificate is not null)
        {
            builder.UseContentRoot(Path.GetFullPath("samples/LmStreaming.Sample"));
        }

        // Isolate conversation storage to this factory's temp SQLite file. Set BEFORE the _settings loop
        // so a test that deliberately overrides LmStreaming:ConversationDbPath still wins (UseSetting is
        // last-wins). Driving the real config key exercises the production store construction path
        // (SqliteConversationStore inside IndexedConversationStore) rather than swapping in a different
        // store instance.
        builder.UseSetting("LmStreaming:ConversationDbPath", _conversationDbPath);

        // Per-test host configuration, applied before ConfigureTestServices so the options the sample
        // binds at startup (collaboration above all) see the overridden values.
        if (_settings is not null)
        {
            foreach (var (key, value) in _settings)
            {
                builder.UseSetting(key, value);
            }
        }

        builder.ConfigureTestServices(services =>
        {
            if (_callbackPort is { } callbackPort)
            {
                services.AddSingleton<IStartupFilter>(new GatewayCallbackOnlyStartupFilter(callbackPort));
            }
            if (_localTestSecret is not null)
            {
                services.AddSingleton<LmStreaming.Sample.Identity.IRequestPrincipalSource>(
                    sp => new MiniAppLocalTestPrincipalSource(
                        sp.GetRequiredService<IHostEnvironment>(),
                        _localTestSecret,
                        _fixedPort!.Value
                    )
                );
            }

            // ConfigureTestServices runs after Program.cs's default registrations, so
            // AddSingleton + RemoveAll last-wins semantics guarantee our builder is resolved.
            // For *-mock modes the builder is unused (real CLI drives the in-process mock host),
            // so leave the default registration in place when none is supplied.
            if (_builder is not null)
            {
                services.RemoveAll<ITestAgentBuilder>();
                services.AddSingleton(_builder);
            }

            // Swap the gateway-backed catalog client for a fake so marketplace scenarios run with
            // no live gateway. Left untouched when null (non-marketplace tests keep the real client,
            // which simply reports the gateway offline if asked).
            if (_catalogClient is not null)
            {
                services.RemoveAll<IMarketplaceCatalogClient>();
                services.AddSingleton(_catalogClient);
                services.RemoveAll<WorkspaceCatalogCompatibilityService>();
                services.AddSingleton<WorkspaceCatalogCompatibilityService>();
            }

            // Keep ToolCatalog and its controller real; isolate only unrelated external discovery
            // when a scenario explicitly supplies a typed probe.
            if (_sandboxToolCatalogProbe is not null)
            {
                services.RemoveAll<ISandboxToolCatalogProbe>();
                services.AddSingleton(_sandboxToolCatalogProbe);
            }

            // Swap the discovery-backed ProviderRegistry for one seeded with stub Copilot models and
            // the Copilot token gate forced on, so the discovered models render as *available* providers
            // without a real gh/Copilot login. Registered only as the concrete type (ProvidersController
            // and the agent factory both resolve ProviderRegistry directly), so RemoveAll + AddSingleton
            // last-wins fully replaces it. Left untouched when null (every non-dropdown scenario).
            if (_copilotModels is not null)
            {
                services.RemoveAll<ProviderRegistry>();
                services.AddSingleton(
                    new ProviderRegistry(
                        probe: null,
                        mockHostIsRunning: () => false,
                        copilotModels: _copilotModels,
                        copilotTokenAvailable: () => true
                    )
                );
            }

            // Stand-in sandbox gateway: rebuild the gateway lifetime + registry around the capturing
            // handler so a Workspace-Agent turn provisions a sandbox in-process (no live gateway), and
            // isolate the workspace store to a temp dir so test-created workspaces never touch the
            // shared on-disk store. RemoveAll + AddSingleton is last-wins; the hosted-service wrapper
            // (registered as IHostedService) still resolves the replacement lifetime singleton.
            if (_sandboxGatewayHandler is not null)
            {
                var sandboxOptions = _sandboxOptions!;

                services.RemoveAll<SandboxGatewayOptions>();
                services.AddSingleton(sandboxOptions);
                if (_sandboxGatewayHandler is CapturingSandboxGatewayHandler)
                {
                    services.AddKeyedSingleton<HttpMessageHandler>(
                        Program.SandboxMcpTransportHandlerKey,
                        _sandboxGatewayHandler
                    );
                }

                services.RemoveAll<IWorkspaceStore>();
                var workspacesPath = Path.Combine(Path.GetDirectoryName(_conversationPath)!, "workspaces");
                services.AddSingleton<IWorkspaceStore>(
                    new FileWorkspaceStore(workspacesPath, sandboxOptions.ResolveWorkspace().Leaf)
                );

                services.RemoveAll<SandboxGatewayLifetime>();
                services.AddSingleton(sp => new SandboxGatewayLifetime(
                    sp.GetRequiredService<SandboxGatewayOptions>(),
                    sp.GetRequiredService<ILogger<SandboxGatewayLifetime>>(),
                    new HttpClient(_sandboxGatewayHandler, disposeHandler: false)
                ));

                services.RemoveAll<SandboxSessionRegistry>();
                services.AddSingleton(sp => new SandboxSessionRegistry(
                    sp.GetRequiredService<SandboxGatewayLifetime>(),
                    sp.GetRequiredService<SandboxGatewayOptions>(),
                    sp.GetRequiredService<ILogger<SandboxSessionRegistry>>(),
                    new HttpClient(_sandboxGatewayHandler, disposeHandler: false),
                    sp.GetRequiredService<AuthOptions>(),
                    sp.GetRequiredService<SessionSecretStore>()
                ));
            }
        });
    }

    private sealed class GatewayCallbackOnlyStartupFilter(int port) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(
                    async (context, nextRequest) =>
                    {
                        if (
                            context.Connection.LocalPort == port
                            && (
                                !HttpMethods.IsPost(context.Request.Method)
                                || !string.Equals(
                                    context.Request.Path.Value,
                                    "/api/discovery/context_discovery",
                                    StringComparison.Ordinal
                                )
                            )
                        )
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            return;
                        }
                        await nextRequest(context);
                    }
                );
                next(app);
            };
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // Idempotent — base.EnsureServer may re-enter after its (TestServer) cast fails
        // below, so skip rebuilding if we already have a running Kestrel host.
        if (_kestrelHost != null)
        {
            return _kestrelHost;
        }

        // Replace TestServer with Kestrel on an ephemeral loopback port. UseKestrel is
        // registered last, so it wins when the DI container resolves IServer.
        builder.ConfigureWebHost(webHost =>
        {
            if (_httpsCertificate is null)
            {
                webHost.UseKestrel();
                webHost.UseUrls($"http://127.0.0.1:{_fixedPort ?? 0}");
            }
            else
            {
                webHost.UseKestrel(options =>
                {
                    options.Listen(IPAddress.Loopback, _fixedPort!.Value, listen => listen.UseHttps(_httpsCertificate));
                    if (_callbackPort is { } callbackPort)
                    {
                        options.Listen(IPAddress.Loopback, callbackPort);
                    }
                });
            }
        });

        var host = builder.Build();
        host.Start();

        var server = host.Services.GetRequiredService<IServer>();
        var addressesFeature =
            server.Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Kestrel did not expose IServerAddressesFeature.");

        _serverAddress = _httpsCertificate is null
            ? addressesFeature.Addresses.FirstOrDefault()
                ?? throw new InvalidOperationException("Kestrel did not bind to any address.")
            : $"https://site.lvh.me:{_fixedPort}";
        _kestrelHost = host;

        return host;
    }

    /// <summary>
    /// Triggers <see cref="WebApplicationFactory{TEntryPoint}.Server"/>, which runs through
    /// <c>EnsureServer → CreateHost</c> (our override builds + starts Kestrel) and then
    /// attempts <c>(TestServer)IServer</c>. We swallow the resulting
    /// <see cref="InvalidCastException"/>: our Kestrel host is already running and we have
    /// the bound URL.
    /// </summary>
    private void EnsureStarted()
    {
        if (_kestrelHost != null)
        {
            return;
        }

        try
        {
            _ = Server;
        }
        catch (InvalidCastException)
        {
            // Expected — base class cannot cast KestrelServer to TestServer. Our CreateHost
            // override has already captured _kestrelHost and _serverAddress by this point.
        }

        if (_kestrelHost == null)
        {
            throw new InvalidOperationException("Kestrel host was not captured — CreateHost override did not run.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing && _kestrelHost != null)
            {
                // Short stop timeout so long-lived WebSocket connections don't block teardown.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    _kestrelHost.StopAsync(cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) { }

                _kestrelHost.Dispose();
                _kestrelHost = null;
            }

            var factoryTempDirectory = Directory.GetParent(_conversationPath)?.FullName;
            if (!string.IsNullOrWhiteSpace(factoryTempDirectory) && Directory.Exists(factoryTempDirectory))
            {
                TryDeleteFactoryTempDirectory(factoryTempDirectory);
            }
        }
        finally
        {
            if (disposing)
            {
                Environment.SetEnvironmentVariable("LM_PROVIDER_MODE", null);
            }

            // Base dispose is null-safe on its internal _server/_host, so calling it is fine
            // even though its EnsureServer path threw during startup.
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Deletes the factory's temp directory, tolerating a writer that outlived the host stop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host stop above is bounded at 5 seconds so a long-lived WebSocket cannot wedge teardown,
    /// and a stop that exceeds it is swallowed. That is deliberate, but it means teardown can reach
    /// this point while a background handler — a daemon run mid-conversation, most often — is still
    /// appending under <c>conversations/</c>.
    /// </para>
    /// <para>
    /// A recursive delete is not atomic: it enumerates, deletes the children it saw, then removes the
    /// now-supposedly-empty parent. A file created between those two steps makes the final step throw
    /// <see cref="IOException"/> "Directory not empty" — even though every file that existed at
    /// enumeration time was deleted. Retrying is the fix that matches that shape, because the writer
    /// is finishing, not restarting.
    /// </para>
    /// <para>
    /// If it still will not go, the failure is SWALLOWED, and that is the point: this runs in
    /// <see cref="Dispose"/>, after the test's assertions have already passed. Letting a temp-directory
    /// cleanup failure surface turns a green test red for a reason that has nothing to do with what it
    /// asserted — which is exactly how this was first seen on CI, as a passing deep-link test reported
    /// as failed. The directory is under the OS temp root and is reclaimed there.
    /// </para>
    /// </remarks>
    /// <param name="path">Directory to remove.</param>
    /// <param name="delete">
    /// Seam for the delete itself. Defaults to <see cref="DetachedStoreTeardown.Purge(string)"/> — the
    /// same detach-then-delete used by every other <c>FileConversationStore</c> root in the solution,
    /// which additionally guards against the #477 legal-success-window class; a test substitutes it
    /// because the interesting cases — a transient failure that clears, and one that never does —
    /// cannot be provoked portably. Holding a file handle blocks removal on Windows and does not on
    /// Linux, so an OS-level reproduction would assert different things on the two platforms, and this
    /// runs on both. This method's own retry-and-swallow loop still wraps whatever the delegate does,
    /// so a root <see cref="DetachedStoreTeardown.Purge(string)"/> cannot detach is retried here too,
    /// and only reported — never thrown — once the budget below is exhausted; see the class remarks for
    /// why a throw must not reach <see cref="Dispose"/>.
    /// </param>
    internal static void TryDeleteFactoryTempDirectory(string path, Action<string>? delete = null)
    {
        delete ??= static target => DetachedStoreTeardown.Purge(target);

        const int Attempts = 5;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                delete(path);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                // Someone else won the race to remove it. That is the desired end state.
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == Attempts)
                {
                    // Deliberately not rethrown — see the remarks. Reported so a genuine leak is still
                    // visible in the test output rather than silently normal.
                    Console.WriteLine(
                        $"[BrowserWebAppFactory] Could not remove temp directory '{path}' after "
                            + $"{Attempts} attempts ({e.GetType().Name}: {e.Message}). Leaving it for the "
                            + "OS temp reclaim; the test result is unaffected."
                    );
                    return;
                }

                Thread.Sleep(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }
    }
}
