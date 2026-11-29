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

    public static TheoryData<string, string, Type> Rows()
    {
        var rows = new TheoryData<string, string, Type>();
        foreach (
            var call in new[]
            {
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
            }
        )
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
        var (method, isTarget, act) = Call(client, call);
        handler.On(request => request.Method == method && isTarget(request.RequestUri!), _ => InCharset(charset));
        // The workspace mount lookup that file and command calls make first is answered normally.
        handler.OnJson(
            HttpMethod.Get,
            $"/sandboxes/{SessionId}",
            """{"session_id":"sess-1","container_id":null,"volumes":{"workspace":{"container_path":"/workspace","read_only":false,"id":7}}}"""
        );

        var thrown = (await act.Should().ThrowAsync<SandboxException>()).Which;

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.StatusCode.Should().Be(200);
        thrown.Message.Should().Contain("malformed");
        thrown.InnerException.Should().BeOfType(decoderCause);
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
            request => request.RequestUri!.AbsolutePath == "/",
            _ => InCharset(charset, """{"version":"0.1.23"}""")
        );

        var version = await client.GetGatewayVersionAsync();

        version.Should().BeNull();
    }

    private static (HttpMethod Method, Func<Uri, bool> IsTarget, Func<Task> Act) Call(
        SandboxClient client,
        string call
    ) =>
        call switch
        {
            "list-sandboxes" => (
                HttpMethod.Get,
                uri => uri.AbsolutePath == "/api/v1/sandboxes",
                () => client.ListAsync()
            ),
            "agents" => (
                HttpMethod.Get,
                Ends($"/sandboxes/{SessionId}/agents"),
                () => client.ListAgentsAsync(SessionId)
            ),
            "mcp-servers" => (
                HttpMethod.Get,
                Ends($"/sandboxes/{SessionId}/mcp-servers"),
                () => client.GetMcpServersAsync(SessionId)
            ),
            "skills" => (
                HttpMethod.Get,
                Ends($"/sandboxes/{SessionId}/skills"),
                () => client.GetSkillsAsync(SessionId)
            ),
            "preview" => (HttpMethod.Get, Ends("/marketplaces/preview"), () => client.PreviewMarketplacesAsync()),
            "discovered" => (
                HttpMethod.Get,
                Ends($"/sandboxes/{SessionId}/discovered"),
                () => client.ListDiscoveredAsync(SessionId, agentId: null)
            ),
            "backup-snapshots" => (
                HttpMethod.Get,
                Ends("/backup/snapshots"),
                () => client.ListBackupSnapshotsAsync("ws", partitionProperties: null)
            ),
            "command-submit" => (
                HttpMethod.Post,
                Ends($"/sandboxes/{SessionId}/operations"),
                () => client.ExecuteAsync(SessionId, new SandboxCommand(["echo", "hi"], operationId: "op-1"))
            ),
            "write-file" => (
                HttpMethod.Put,
                uri => uri.AbsolutePath.Contains($"/sandboxes/{SessionId}/files/", StringComparison.Ordinal),
                () => client.WriteFileBytesAsync(SessionId, "a.txt", [1, 2, 3])
            ),
            "list-directory" => (
                HttpMethod.Get,
                uri => uri.AbsolutePath.Contains($"/sandboxes/{SessionId}/directories/", StringComparison.Ordinal),
                () => client.ListDirectoryEntriesAsync(SessionId, ".")
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
        };

    private static Func<Uri, bool> Ends(string suffix) =>
        uri => uri.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal);

    private static HttpResponseMessage InCharset(string charset, string body = "{}")
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"application/json; charset={charset}");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}
