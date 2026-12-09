using System.Net;
using System.Text;
using AchieveAi.LmDotnetTools.LmAgentInfra.Auth;
using AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace AchieveAi.LmDotnetTools.LmAgentInfra.Tests.Sandbox;

/// <summary>
/// Pins the freshness window that keeps the gateway liveness probe off the per-turn hot path (#93).
/// </summary>
/// <remarks>
/// The probe exists to notice idle EVICTION, which takes the gateway minutes. Running it on every
/// workspace-agent session acquisition — once per turn, blocking a thread-pool thread under the
/// sync-over-async call site — asks a question whose answer was already known seconds ago. These tests
/// fix both edges of the window: inside it no round-trip happens at all, past it the probe runs again,
/// and nothing about what a probe DOES when it fails changes. The same gateway also counts creates, which
/// pins that a caller that gave up never starts one.
/// </remarks>
public class SandboxSessionLivenessFreshnessTests
{
    private const string GatewayBaseUrl = "http://localhost:3000";

    /// <summary>Comfortably longer than the registry's window, so "expired" is not a boundary guess.</summary>
    private static readonly TimeSpan PastTheWindow = TimeSpan.FromSeconds(45);

    /// <summary>Comfortably shorter than it, for the same reason.</summary>
    private static readonly TimeSpan InsideTheWindow = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task GetOrCreateLiveSession_WithinTheFreshnessWindow_DoesNotProbeTheGatewayAgain()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var registry = CreateRegistry(out var gateway, clock);

        // The first acquisition still probes: a create says the gateway minted the session, not that a
        // GET for it under this credential resolves. The window is opened by the probe, nothing else.
        var first = await registry.GetOrCreateLiveSessionAsync();
        first.SessionId.Should().Be("sess-1");
        gateway.LivenessGets.Should().Equal(["sess-1"]);

        // Two more turns, both inside the window that probe opened.
        clock.Advance(InsideTheWindow);
        var second = await registry.GetOrCreateLiveSessionAsync();
        clock.Advance(TimeSpan.FromSeconds(5));
        var third = await registry.GetOrCreateLiveSessionAsync();

        second.SessionId.Should().Be("sess-1", "the live session is reused, not recreated");
        third.SessionId.Should().Be("sess-1");
        gateway
            .LivenessGets.Should()
            .Equal(
                ["sess-1"],
                "back-to-back turns inside the freshness window must cost no further gateway round-trip"
            );
        gateway.Creates.Should().Be(1, "skipping the probe must not be confused with skipping the cache");
    }

    [Fact]
    public async Task GetOrCreateLiveSession_OnceTheWindowExpires_ProbesAgainAndReopensIt()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var registry = CreateRegistry(out var gateway, clock);

        _ = await registry.GetOrCreateLiveSessionAsync();
        gateway.LivenessGets.Should().Equal(["sess-1"], "the first acquisition opens the window");

        // Past the window: the session is now old enough that eviction is a real possibility again.
        clock.Advance(PastTheWindow);
        var afterExpiry = await registry.GetOrCreateLiveSessionAsync();

        afterExpiry.SessionId.Should().Be("sess-1");
        gateway
            .LivenessGets.Should()
            .Equal(["sess-1", "sess-1"], "an expired window must put the probe back on the acquisition");

        // That probe's success is itself a confirmation, so it reopens the window rather than leaving
        // every subsequent turn probing forever.
        clock.Advance(InsideTheWindow);
        _ = await registry.GetOrCreateLiveSessionAsync();
        gateway
            .LivenessGets.Should()
            .Equal(
                ["sess-1", "sess-1"],
                "a successful probe re-verifies the session, so the next turn inside the window skips again"
            );

        clock.Advance(PastTheWindow);
        _ = await registry.GetOrCreateLiveSessionAsync();
        gateway
            .LivenessGets.Should()
            .Equal(["sess-1", "sess-1", "sess-1"], "and the reopened window expires on the same terms as the first");
    }

    [Fact]
    public async Task GetOrCreateLiveSession_WhenTheProbeFinds404_StillRecreatesImmediately()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var registry = CreateRegistry(out var gateway, clock);

        _ = await registry.GetOrCreateLiveSessionAsync();

        // The gateway forgets the session while it sits idle — exactly what the probe is for.
        gateway.Evict("sess-1");
        clock.Advance(PastTheWindow);

        var recreated = await registry.GetOrCreateLiveSessionAsync();

        recreated
            .SessionId.Should()
            .Be(
                "sess-2",
                "the freshness window may only suppress a probe whose answer is already known; a probe that "
                    + "does run and finds the session gone must invalidate it as immediately as before"
            );
        gateway.Creates.Should().Be(2);
        gateway.LivenessGets.Should().Equal(["sess-1", "sess-1"]);

        // The replacement inherits nothing: it is probed on its own first acquisition, and that probe
        // is what opens a window for it.
        var next = await registry.GetOrCreateLiveSessionAsync();
        next.SessionId.Should().Be("sess-2");
        gateway
            .LivenessGets.Should()
            .Equal(
                ["sess-1", "sess-1", "sess-2"],
                "the recreated session earns its own window rather than inheriting the evicted one's"
            );

        clock.Advance(InsideTheWindow);
        _ = await registry.GetOrCreateLiveSessionAsync();
        gateway
            .LivenessGets.Should()
            .Equal(["sess-1", "sess-1", "sess-2"], "and once opened, that window behaves like any other");
    }

    /// <summary>
    /// A caller that gives up while an evicted session is being recreated (a REST turn past its deadline) starts no
    /// create: nobody would wait for it. A session already cached is still handed to a caller that gave up, and the
    /// emptied slot is left for the next live caller to fill.
    /// </summary>
    [Fact]
    public async Task GetOrCreateLiveSession_ACallerThatGaveUpBeforeTheRecreate_StartsNoCreate()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var gaveUp = new CancellationTokenSource();
        await using var registry = CreateRegistry(
            out var gateway,
            clock,
            // The caller's deadline passes while the recreate re-reads the workspace, which ignores the token.
            reloadWorkspaceRef: async (_, _) =>
            {
                await gaveUp.CancelAsync();
                return null;
            }
        );

        _ = await registry.GetOrCreateLiveSessionAsync();
        var cached = await registry.GetOrCreateSessionAsync(
            new WorkspaceRef(SandboxSessionRegistry.DefaultWorkspaceId),
            new CancellationToken(true)
        );
        cached.SessionId.Should().Be("sess-1", "a cached session is shared, so a cancelled token never refuses it");

        gateway.Evict("sess-1");
        clock.Advance(PastTheWindow);

        await FluentActions
            .Awaiting(() => registry.GetOrCreateLiveSessionAsync(ct: gaveUp.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        gateway.Creates.Should().Be(1, "the evicted slot is not refilled for a caller that gave up");

        var recreated = await registry.GetOrCreateLiveSessionAsync();
        recreated.SessionId.Should().Be("sess-2", "the next live caller recreates into the slot left empty");
        gateway.Creates.Should().Be(2);
    }

    /// <summary>
    /// With nothing cached, a caller whose token is already cancelled starts no create, in a workspace's shared
    /// sandbox and in a conversation's dedicated one alike, and leaves the slot empty for the next caller.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("thread-dedicated")]
    public async Task GetOrCreateSession_WithNothingCached_StartsNoCreateForACallerThatGaveUp(string? ownerThreadId)
    {
        await using var registry = CreateRegistry(out var gateway, new ManualTimeProvider(DateTimeOffset.UnixEpoch));
        var workspace = new WorkspaceRef("workspace-1", OwnerThreadId: ownerThreadId);

        await FluentActions
            .Awaiting(() => registry.GetOrCreateSessionAsync(workspace, new CancellationToken(true)))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        gateway.Creates.Should().Be(0);

        var created = await registry.GetOrCreateSessionAsync(workspace);
        created.SessionId.Should().Be("sess-1");
        gateway.Creates.Should().Be(1);
    }

    /// <summary>
    /// Builds a registry over <see cref="FakeGateway"/> with the test's clock behind the freshness
    /// window.
    /// </summary>
    private static SandboxSessionRegistry CreateRegistry(
        out FakeGateway gateway,
        TimeProvider clock,
        Func<string, CancellationToken, Task<WorkspaceRef?>>? reloadWorkspaceRef = null
    )
    {
        var fake = new FakeGateway();
        gateway = fake;

        var options = new SandboxGatewayOptions { BaseUrl = GatewayBaseUrl };

        // The lifetime gets its OWN handler, deliberately not `fake`. It is a separate transport in
        // production, and pointing it at the recording handler would fold its traffic into LivenessGets —
        // the one list every assertion here reads. Named rather than inlined so it is clear this instance
        // is intentionally never inspected.
        var lifetimeGateway = new FakeGateway();
        var lifetime = new SandboxGatewayLifetime(
            options,
            NullLogger<SandboxGatewayLifetime>.Instance,
            new HttpClient(lifetimeGateway)
        );

        return new SandboxSessionRegistry(
            lifetime,
            options,
            NullLogger<SandboxSessionRegistry>.Instance,
            new HttpClient(fake),
            new AuthOptions(),
            new SessionSecretStore(
                Path.Combine(Path.GetTempPath(), "lmagentinfra-test-secrets", Guid.NewGuid().ToString("N")),
                NullLogger<SessionSecretStore>.Instance
            ),
            reloadWorkspaceRef: reloadWorkspaceRef,
            timeProvider: clock
        );
    }

    /// <summary>
    /// Minimal in-memory sandbox gateway: hands out a fresh session id per create and answers a liveness
    /// GET for any session it still holds. Records every liveness GET it is asked, in order — that list
    /// IS the assertion surface here, since the whole change is about which round-trips do not happen.
    /// </summary>
    private sealed class FakeGateway : HttpMessageHandler
    {
        private readonly HashSet<string> _evicted = [];
        private int _creates;

        /// <summary>Session ids the registry probed, in order.</summary>
        public List<string> LivenessGets { get; } = [];

        /// <summary>How many sessions the gateway was asked to create.</summary>
        public int Creates => Volatile.Read(ref _creates);

        /// <summary>Makes the gateway forget <paramref name="sessionId"/>, as an idle eviction does.</summary>
        public void Evict(string sessionId)
        {
            lock (_evicted)
            {
                _ = _evicted.Add(sessionId);
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;

            if (request.Method == HttpMethod.Delete)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            if (request.Method == HttpMethod.Post)
            {
                var created = Interlocked.Increment(ref _creates);
                return Task.FromResult(SessionResponse($"sess-{created}"));
            }

            // Anything else is a GET: either the gateway health probe (no session segment) or the
            // per-acquisition liveness probe this suite is about.
            var sessionId = path.StartsWith("/api/v1/sandboxes/", StringComparison.Ordinal)
                ? path["/api/v1/sandboxes/".Length..]
                : null;
            if (string.IsNullOrEmpty(sessionId))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            bool evicted;
            lock (_evicted)
            {
                evicted = _evicted.Contains(sessionId);
            }

            lock (LivenessGets)
            {
                LivenessGets.Add(sessionId);
            }

            return Task.FromResult(
                evicted
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{ \"error\": \"not found\" }", Encoding.UTF8, "application/json"),
                    }
                    : SessionResponse(sessionId)
            );
        }

        /// <summary>The gateway's session document, as both a create response and a liveness answer.</summary>
        private static HttpResponseMessage SessionResponse(string sessionId)
        {
            var body = $$"""
                { "session_id": "{{sessionId}}", "container_id": "c-{{sessionId}}",
                  "volumes": { "workspace": { "container_path": "/workspace", "read_only": false } } }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
