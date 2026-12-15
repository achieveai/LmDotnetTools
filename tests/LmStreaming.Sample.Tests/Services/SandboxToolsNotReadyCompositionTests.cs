using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using LmStreaming.Sample.Tests.Services.RemoteMcp;
using Microsoft.Extensions.DependencyInjection;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// A sandbox gateway that refuses <c>tools/list</c> (503 <c>session_sources_warming</c> while a reloaded session
/// restores its skills) fails the agent build with a retryable 503; it never pools an agent without its sandbox tools.
/// </summary>
/// <remarks>
/// Composition-root on purpose: the refusal is decided inside <c>Program.cs</c>'s pool agent factory, and the failure
/// it replaces was silent (the MCP provider turned the refused listing into zero tools and the build went on). Only
/// the sandbox gateway, its MCP endpoint and the marketplace catalog are faked; the registry, the pool, the factory,
/// the controllers and the stores are the production types.
/// </remarks>
public sealed class SandboxToolsNotReadyCompositionTests
{
    private const string ToolsJson = """
        [{"name":"Bash","description":"Run a command","inputSchema":{"type":"object","properties":{"command":{"type":"string"}}}},
         {"name":"Read","description":"Read a file","inputSchema":{"type":"object","properties":{"path":{"type":"string"}}}}]
        """;

    private static readonly AgentProfile WorkspaceMode = SystemChatModes.GetById(SystemChatModes.WorkspaceAgentModeId)!;

    private const string BrowserOnlyToolsJson = """
        [{"name":"Browser","description":"Drive a browser","inputSchema":{"type":"object","properties":{"url":{"type":"string"}}}}]
        """;

    private static readonly AgentProfile WorkflowAuthorMode = SystemChatModes.GetById(
        SystemChatModes.WorkflowAuthorModeId
    )!;

    [Fact]
    public async Task A_refused_sandbox_tool_listing_fails_the_build_with_a_503_and_the_retry_gets_the_tools()
    {
        var mcp = new WarmingSandboxMcp(new FakeRemoteMcpHandler(ToolsJson)) { Warming = true };
        await using var host = NewHost(mcp);
        var threadId = await NewWorkspaceConversationAsync(host);
        var pool = host.Services.GetRequiredService<MultiTurnAgentPool>();
        var registry = host.Services.GetRequiredService<SandboxSessionRegistry>();
        using var client = host.CreateClient();

        using var refused = await SendAsync(client, threadId);

        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "a caller retries a 503");
        (await refused.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"sandbox_unavailable\"");
        mcp.RefusedListings.Should().Be(1, "the build asked for the tools once and was refused");
        pool.HasAgent(threadId).Should().BeFalse("an agent without its sandbox tools must not be pooled");
        mcp.ClosedSessions.Should().Be(1, "the client the refused build opened is disposed, which ends its session");
        registry
            .GetThreads(FirstSessionId)
            .Should()
            .NotContain(threadId, "a refused build takes back the routing membership it created");

        // The gateway finishes restoring the session; the caller's retry of the same send builds the agent.
        mcp.Warming = false;
        using var accepted = await SendAsync(client, threadId);

        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        mcp.ServedListings.Should().Be(1, "the retry's build listed the sandbox tools");
        var loop = (MultiTurnAgentLoop)pool.GetOrCreateAgent(threadId, WorkspaceMode);
        loop.RegisteredToolNames.Should().Contain(["Bash", "Read"], "the pooled agent has its sandbox tools");
        mcp.ClosedSessions.Should().Be(1, "the pooled agent keeps its client open");
        registry.GetThreads(FirstSessionId).Should().Contain(threadId);
    }

    /// <summary>
    /// Only an empty listing is refused. A gateway that lists tools, none of which the mode selects (Browser is never
    /// registered from the sandbox), is ready: the build is admitted with no sandbox tools.
    /// </summary>
    [Fact]
    public async Task A_listing_with_no_selectable_tool_still_admits_the_build()
    {
        var mcp = new WarmingSandboxMcp(new FakeRemoteMcpHandler(BrowserOnlyToolsJson));
        await using var host = NewHost(mcp);
        var threadId = await NewWorkspaceConversationAsync(host);
        var pool = host.Services.GetRequiredService<MultiTurnAgentPool>();
        using var client = host.CreateClient();

        using var accepted = await SendAsync(client, threadId);

        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        mcp.ServedListings.Should().Be(1);
        var loop = (MultiTurnAgentLoop)pool.GetOrCreateAgent(threadId, WorkspaceMode);
        loop.RegisteredToolNames.Should().NotContain(["Browser", "Bash", "Read"]);
    }

    /// <summary>
    /// A switch that keeps the sandbox session borrows the live agent's client. Refused because the listing is, the
    /// switch leaves the live agent in place and must not dispose the client it only borrowed: the old agent's tools
    /// still call through it.
    /// </summary>
    [Fact]
    public async Task A_refused_switch_leaves_the_borrowed_client_serving_the_live_agent()
    {
        var mcp = new WarmingSandboxMcp(new FakeRemoteMcpHandler(ToolsJson));
        await using var host = NewHost(mcp);
        var threadId = await NewWorkspaceConversationAsync(host);
        var pool = host.Services.GetRequiredService<MultiTurnAgentPool>();
        var registry = host.Services.GetRequiredService<SandboxSessionRegistry>();
        var live = (MultiTurnAgentLoop)pool.GetOrCreateAgent(threadId, WorkspaceMode);
        mcp.Warming = true;

        var switching = () => pool.SwitchModeAsync(threadId, WorkflowAuthorMode);

        _ = await switching.Should().ThrowAsync<SandboxSessionUnavailableException>();
        mcp.RefusedListings.Should().Be(1, "the switch listed through the borrowed client and was refused");
        mcp.ClosedSessions.Should().Be(0, "a borrowed client belongs to the live agent and is not disposed");
        pool.GetOrCreateAgent(threadId, WorkspaceMode).Should().BeSameAs(live);
        registry.GetThreads(FirstSessionId).Should().Contain(threadId, "the live agent keeps its routing");
        var bash = ToolHandlers(live)["Bash"];
        var result = await bash("""{"command":"true"}""", new ToolCallContext(), CancellationToken.None);
        result.ResultText.Should().Be("ok", "the live agent's Bash still calls through the borrowed client");
    }

    private const string FirstSessionId = "sess-1";

    private static FakeGatewayWebAppFactory NewHost(WarmingSandboxMcp mcp) =>
        new(
            new SessionCreatingGateway(),
            "lm-sandbox-tools-not-ready-test",
            configureServices: services =>
                services.AddKeyedSingleton<HttpMessageHandler>(Program.SandboxMcpTransportHandlerKey, mcp)
        );

    /// <summary>A conversation stored as an S2S caller's is: on a new workspace, in Workspace Agent mode.</summary>
    private static async Task<string> NewWorkspaceConversationAsync(FakeGatewayWebAppFactory host)
    {
        var workspace = await host
            .Services.GetRequiredService<IWorkspaceStore>()
            .CreateAsync(new WorkspaceCreate { Name = "Proj" });
        var threadId = $"judge-{Guid.NewGuid():N}";
        await host
            .Services.GetRequiredService<IConversationStore>()
            .UpdateMetadataAsync(
                threadId,
                _ => new ThreadMetadata
                {
                    ThreadId = threadId,
                    LastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Properties = ImmutableDictionary<string, object>
                        .Empty.Add(MultiTurnAgentPool.WorkspacePropertyKey, workspace.Id)
                        .Add(MultiTurnAgentPool.ModePropertyKey, WorkspaceMode.Id),
                }
            );
        return threadId;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string threadId) =>
        client.PostAsJsonAsync($"/api/conversations/{threadId}/messages", new { text = "review" });

    /// <summary>The handlers the loop dispatches tool calls to (the model's tools, by name).</summary>
    private static IDictionary<string, ToolHandler> ToolHandlers(MultiTurnAgentLoop loop) =>
        (IDictionary<string, ToolHandler>)
            typeof(MultiTurnAgentLoop)
                .GetField("_toolHandlers", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(loop)!;

    /// <summary>
    /// The sandbox MCP endpoint over <see cref="FakeRemoteMcpHandler"/>: while <see cref="Warming"/> it answers
    /// <c>tools/list</c> as the gateway does while a reloaded session restores its skills; everything else, and every
    /// request once warm, goes to the fake server.
    /// </summary>
    private sealed class WarmingSandboxMcp(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int _refused;
        private int _served;
        private int _closed;

        public volatile bool Warming;

        public int RefusedListings => Volatile.Read(ref _refused);

        public int ServedListings => Volatile.Read(ref _served);

        /// <summary>MCP sessions ended by a client's disposal (its DELETE).</summary>
        public int ClosedSessions => Volatile.Read(ref _closed);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (request.Method == HttpMethod.Delete)
            {
                _ = Interlocked.Increment(ref _closed);
            }

            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            if (body.Contains("\"tools/list\"", StringComparison.Ordinal))
            {
                if (Warming)
                {
                    _ = Interlocked.Increment(ref _refused);
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent(
                            """{"error":"session_sources_warming","retryable":true}""",
                            Encoding.UTF8,
                            "application/json"
                        ),
                    };
                }

                _ = Interlocked.Increment(ref _served);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>In-memory sandbox gateway: answers each create with a new session, and every other call with 200.</summary>
    private sealed class SessionCreatingGateway : HttpMessageHandler
    {
        private int _creates;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Method != HttpMethod.Post || !path.EndsWith("/sandboxes", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            var sessionId = $"sess-{Interlocked.Increment(ref _creates)}";
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""
                        { "session_id": "{{sessionId}}", "container_id": "c-{{sessionId}}",
                          "volumes": { "workspace": { "container_path": "/workspace", "read_only": false } } }
                        """,
                        Encoding.UTF8,
                        "application/json"
                    ),
                }
            );
        }
    }
}
