using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Xunit;

namespace AchieveAi.LmDotnetTools.Sandbox.Tests;

/// <summary>
/// AchieveAi.LmDotnetTools#1026: a successful reply whose Content-Type names a charset the runtime cannot decode is a
/// malformed reply (<see cref="SandboxErrorKind.Protocol"/>), never a raw exception. <c>x-bogus</c> is unknown
/// (<see cref="InvalidOperationException"/>); UTF-7 is known but disabled since .NET 5
/// (<see cref="NotSupportedException"/>). The decoder's exception is kept as the cause.
/// </summary>
public sealed class SandboxClientCharsetReplyTests
{
    private const string SessionId = "sess-1";
    private const string OperationId = "op-1";

    public static TheoryData<string, string, Type> Rows()
    {
        var rows = new TheoryData<string, string, Type>();
        foreach (var call in Calls())
        {
            rows.Add(call, "x-bogus", typeof(InvalidOperationException));
            rows.Add(call, "utf-7", typeof(NotSupportedException));
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task A_success_reply_in_an_unreadable_charset_is_Protocol_with_the_decoder_as_cause(
        string call,
        string charset,
        Type decoderCause
    )
    {
        var (client, handler) = TestSupport.CreateBorrowedClient();
        var (method, isTarget, operationId, act) = Call(client, call, CancellationToken.None);
        handler.On(
            request => request.Method == method && isTarget(request.RequestUri!),
            _ => TestSupport.WithCharset("{}", charset)
        );
        AnswerTheWorkspaceMount(handler);

        var thrown = (await act.Should().ThrowAsync<SandboxException>()).Which;

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.StatusCode.Should().Be(200);
        thrown.Message.Should().Contain("malformed");
        thrown.InnerException.Should().BeOfType(decoderCause);
        // A submitted command may already run on the gateway: its id is the caller's only handle to it.
        thrown.OperationId.Should().Be(operationId);
        handler
            .Requests.Should()
            .Contain(request => request.Method == method && isTarget(request.Uri), "the unreadable reply was read");
    }

    [Theory]
    [InlineData("x-bogus")]
    [InlineData("utf-7")]
    public async Task A_version_reply_in_an_unreadable_charset_is_no_readable_version(string charset)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient();
        handler.On(
            request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/",
            _ => TestSupport.WithCharset("""{"version":"0.1.23"}""", charset)
        );

        var version = await client.GetGatewayVersionAsync();

        version.Should().BeNull();
        handler
            .Requests.Should()
            .ContainSingle(request => request.Method == HttpMethod.Get && request.Uri.AbsolutePath == "/");
    }

    public static TheoryData<string> Calls() =>
        [
            "list-sandboxes",
            "agents",
            "mcp-servers",
            "skills",
            "preview",
            "discovered",
            "backup-snapshots",
            "command-submit",
            "write-file",
            "list-directory",
        ];

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_call_cancelled_as_its_unreadable_reply_ends_is_cancelled_not_Protocol(string call)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient();
        using var cts = new CancellationTokenSource();
        var (method, isTarget, _, act) = Call(client, call, cts.Token);
        handler.On(request => request.Method == method && isTarget(request.RequestUri!), _ => CancelAtEnd(cts));
        AnswerTheWorkspaceMount(handler);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_version_probe_cancelled_as_its_unreadable_reply_ends_is_cancelled_not_null()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient();
        using var cts = new CancellationTokenSource();
        handler.On(
            request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/",
            _ => CancelAtEnd(cts)
        );

        var act = () => client.GetGatewayVersionAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static (HttpMethod Method, Func<Uri, bool> IsTarget, string? OperationId, Func<Task> Act) Call(
        SandboxClient client,
        string call,
        CancellationToken ct
    ) =>
        call switch
        {
            "list-sandboxes" => (
                HttpMethod.Get,
                uri => uri.AbsolutePath == "/api/v1/sandboxes",
                null,
                () => client.ListAsync(ct: ct)
            ),
            "agents" => (
                HttpMethod.Get,
                Ends($"/sandboxes/{SessionId}/agents"),
                null,
                () => client.ListAgentsAsync(SessionId, ct)
            ),
            "mcp-servers" => (
                HttpMethod.Get,
                Ends($"/sandboxes/{SessionId}/mcp-servers"),
                null,
                () => client.GetMcpServersAsync(SessionId, ct)
            ),
            "skills" => (
                HttpMethod.Get,
                Ends($"/sandboxes/{SessionId}/skills"),
                null,
                () => client.GetSkillsAsync(SessionId, ct: ct)
            ),
            "preview" => (
                HttpMethod.Get,
                Ends("/marketplaces/preview"),
                null,
                () => client.PreviewMarketplacesAsync(ct: ct)
            ),
            "discovered" => (
                HttpMethod.Get,
                Ends($"/sandboxes/{SessionId}/discovered"),
                null,
                () => client.ListDiscoveredAsync(SessionId, agentId: null, ct: ct)
            ),
            "backup-snapshots" => (
                HttpMethod.Get,
                Ends("/backup/snapshots"),
                null,
                () => client.ListBackupSnapshotsAsync("ws", partitionProperties: null, ct: ct)
            ),
            "command-submit" => (
                HttpMethod.Post,
                Ends($"/sandboxes/{SessionId}/operations"),
                OperationId,
                () => client.ExecuteAsync(SessionId, new SandboxCommand(["echo", "hi"], operationId: OperationId), ct)
            ),
            "write-file" => (
                HttpMethod.Put,
                uri => uri.AbsolutePath.Contains($"/sandboxes/{SessionId}/files/", StringComparison.Ordinal),
                null,
                () => client.WriteFileBytesAsync(SessionId, "a.txt", [1, 2, 3], ct: ct)
            ),
            "list-directory" => (
                HttpMethod.Get,
                uri => uri.AbsolutePath.Contains($"/sandboxes/{SessionId}/directories/", StringComparison.Ordinal),
                null,
                () => client.ListDirectoryEntriesAsync(SessionId, ".", ct: ct)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
        };

    private static Func<Uri, bool> Ends(string suffix) =>
        uri => uri.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal);

    /// <summary>The workspace mount lookup that file and command calls make first, answered normally.</summary>
    private static void AnswerTheWorkspaceMount(FakeGatewayHandler handler) =>
        handler.OnJson(
            HttpMethod.Get,
            $"/sandboxes/{SessionId}",
            """{"session_id":"sess-1","container_id":null,"volumes":{"workspace":{"container_path":"/workspace","read_only":false,"id":7}}}"""
        );

    /// <summary>A 200 in the unknown <c>x-bogus</c> charset that cancels <paramref name="cts"/> as its body ends.</summary>
    private static HttpResponseMessage CancelAtEnd(CancellationTokenSource cts)
    {
        var content = new StreamContent(
            new ScriptedBodyStream(Encoding.UTF8.GetBytes("""{"version":"0.1.23"}"""), chunkSize: 4096)
            {
                OnEnd = cts.Cancel,
            }
        );
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json; charset=x-bogus");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}
