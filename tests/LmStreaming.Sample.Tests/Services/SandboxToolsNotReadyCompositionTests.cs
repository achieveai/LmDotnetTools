using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text;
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

    [Fact]
    public async Task A_refused_sandbox_tool_listing_fails_the_build_with_a_503_and_the_retry_gets_the_tools()
    {
        var mcp = new WarmingSandboxMcp(new FakeRemoteMcpHandler(ToolsJson)) { Warming = true };
        await using var host = new FakeGatewayWebAppFactory(
            new SessionCreatingGateway(),
            "lm-sandbox-tools-not-ready-test",
            configureServices: services =>
                services.AddKeyedSingleton<HttpMessageHandler>(Program.SandboxMcpTransportHandlerKey, mcp)
        );
        var workspace = await host
            .Services.GetRequiredService<IWorkspaceStore>()
            .CreateAsync(new WorkspaceCreate { Name = "Proj" });
        var pool = host.Services.GetRequiredService<MultiTurnAgentPool>();
        var threadId = $"judge-{Guid.NewGuid():N}";
        // Stored as an S2S caller's conversation is: on the workspace, in Workspace Agent mode.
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
        using var client = host.CreateClient();

        using var refused = await client.PostAsJsonAsync(
            $"/api/conversations/{threadId}/messages",
            new { text = "review" }
        );

        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "a caller retries a 503");
        (await refused.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"sandbox_unavailable\"");
        mcp.RefusedListings.Should().Be(1, "the build asked for the tools once and was refused");
        pool.HasAgent(threadId).Should().BeFalse("an agent without its sandbox tools must not be pooled");

        // The gateway finishes restoring the session; the caller's retry builds the agent with its tools.
        mcp.Warming = false;
        _ = pool.GetOrCreateAgent(threadId, WorkspaceMode, "test", null, requestedWorkspaceId: workspace.Id);

        pool.HasAgent(threadId).Should().BeTrue();
        mcp.ServedListings.Should().Be(1, "the retry's build listed the sandbox tools");
    }

    /// <summary>
    /// The sandbox MCP endpoint over <see cref="FakeRemoteMcpHandler"/>: while <see cref="Warming"/> it answers
    /// <c>tools/list</c> as the gateway does while a reloaded session restores its skills; everything else, and every
    /// request once warm, goes to the fake server.
    /// </summary>
    private sealed class WarmingSandboxMcp(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int _refused;
        private int _served;

        public volatile bool Warming;

        public int RefusedListings => Volatile.Read(ref _refused);

        public int ServedListings => Volatile.Read(ref _served);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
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
