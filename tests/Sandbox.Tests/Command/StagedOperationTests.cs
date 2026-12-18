using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;

namespace AchieveAi.LmDotnetTools.Sandbox.Tests.Command;

public sealed class StagedOperationTests
{
    private const string StagePath = "/operations/watch-read/stage";
    private const string StartPath = "/operations/watch-read/start";
    private const string Token = "9448b9fe-c4e5-4239-a9b6-f80d408b949e";
    private const string StageReply = $$"""{"operation_id":"watch-read","start_token":"{{Token}}"}""";
    private const string Running = """{"operation_id":"watch-read","status":"running"}""";
    private const string Succeeded = """
        {"operation_id":"watch-read","status":"succeeded","exit_code":0,
         "artifacts":{"mount_id":7,"stdout_path":"stdout","stderr_path":"stderr"}}
        """;
    private static readonly SandboxCommand S_command = new(
        ["echo", "zebra", "apple"],
        workingDirectory: "reports/daily",
        operationId: "watch-read"
    )
    {
        Environment = new Dictionary<string, string> { ["EXAMPLE"] = "value" },
        MaxOutputBytes = 4096,
        ExecutionTimeout = TimeSpan.FromSeconds(5),
    };

    [Theory]
    [InlineData(HttpStatusCode.Created, HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.OK)]
    public async Task Starts_only_after_authorization_and_sends_the_exact_staged_command(
        HttpStatusCode stageStatus,
        HttpStatusCode startStatus
    )
    {
        var (client, handler) = Client();
        handler
            .OnJson(HttpMethod.Post, StagePath, StageReply, stageStatus)
            .OnJson(HttpMethod.Post, StartPath, Running, startStatus)
            .OnJson(HttpMethod.Get, "/operations/watch-read", Succeeded);
        RegisterOutput(handler);
        var authorizationCalls = 0;

        var result = await client.ExecuteWhenAdmittedAsync(
            "session",
            S_command,
            () =>
            {
                authorizationCalls++;
                handler
                    .Requests.Where(r => r.Method == HttpMethod.Post)
                    .Should()
                    .ContainSingle()
                    .Which.Uri.AbsolutePath.Should()
                    .EndWith(StagePath);
                return true;
            }
        );

        authorizationCalls.Should().Be(1);
        result.Should().NotBeNull();
        result!.StandardOutput.Should().Be("hello");
        result.OperationRecordReleased.Should().BeFalse();
        handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Delete);
        var requests = handler.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
        requests
            .Select(r => r.Uri.AbsolutePath)
            .Should()
            .Equal($"/api/v1/sandboxes/session{StagePath}", $"/api/v1/sandboxes/session{StartPath}");
        var stageBody = JsonNode.Parse(requests[0].Body!)!.AsObject();
        var expected = JsonNode.Parse(
            """
            {"operation_id":"watch-read","executable":"echo","args":["zebra","apple"],
             "env":{"EXAMPLE":"value"},"cwd":{"mount_id":7,"path":"reports/daily"},
             "timeout_secs":5,"max_output_bytes":4096}
            """
        );
        JsonNode.DeepEquals(stageBody, expected).Should().BeTrue();
        var startBody = JsonNode.Parse(requests[1].Body!)!.AsObject();
        startBody["start_token"]!.GetValue<string>().Should().Be(Token);
        startBody.Remove("start_token").Should().BeTrue();
        JsonNode.DeepEquals(stageBody, startBody).Should().BeTrue();
    }

    [Fact]
    public async Task Generated_operation_id_is_deleted_after_both_artifacts_are_read()
    {
        var (client, handler) = Client();
        RegisterGeneratedOperation(
            handler,
            id => JsonResponse(Succeeded.Replace("watch-read", id, StringComparison.Ordinal), HttpStatusCode.Accepted)
        );

        var result = await client.ExecuteWhenAdmittedAsync(
            "session",
            new SandboxCommand(["echo", "hello"]),
            () => true
        );

        var operationId = GeneratedOperationId(handler);
        result.Should().NotBeNull();
        result!.OperationId.Should().Be(operationId).And.NotBeNullOrWhiteSpace();
        result.StandardOutput.Should().Be("hello");
        result.OperationRecordReleased.Should().BeTrue();
        handler
            .Requests.Select(r => r.Method)
            .Should()
            .Equal(HttpMethod.Get, HttpMethod.Post, HttpMethod.Post, HttpMethod.Get, HttpMethod.Get, HttpMethod.Delete);
        handler.Requests[^3].Uri.Query.Should().Contain("path=stdout");
        handler.Requests[^2].Uri.Query.Should().Contain("path=stderr");
        handler.Requests[^1].Uri.AbsolutePath.Should().Be($"/api/v1/sandboxes/session/operations/{operationId}");
    }

    [Fact]
    public async Task Invalid_utf8_in_start_reply_stops_before_result_recovery()
    {
        var (client, handler) = Client();
        RegisterGeneratedOperation(
            handler,
            id =>
            {
                var json = Succeeded.Replace(
                    "\"operation_id\":\"watch-read\"",
                    $"\"operation_id\":\"{id}\",\"created_at\":\"?\"",
                    StringComparison.Ordinal
                );
                var bytes = Encoding.UTF8.GetBytes(json);
                bytes[Array.IndexOf(bytes, (byte)'?')] = 0xff;
                return new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new ByteArrayContent(bytes)
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
                    },
                };
            }
        );

        Func<Task> execute = () =>
            client.ExecuteWhenAdmittedAsync("session", new SandboxCommand(["echo", "hello"]), () => true);
        var error = await execute.Should().ThrowAsync<SandboxException>();

        var operationId = GeneratedOperationId(handler);
        error.Which.Kind.Should().Be(SandboxErrorKind.Protocol);
        error.Which.OperationId.Should().Be(operationId);
        error.Which.StatusCode.Should().Be((int)HttpStatusCode.Accepted);
        const string sessionPath = "/api/v1/sandboxes/session";
        handler
            .Requests.Select(r => (r.Method, r.Uri.AbsolutePath))
            .Should()
            .Equal(
                (HttpMethod.Get, sessionPath),
                (HttpMethod.Post, $"{sessionPath}/operations/{operationId}/stage"),
                (HttpMethod.Post, $"{sessionPath}/operations/{operationId}/start")
            );
    }

    [Fact]
    public async Task Refusal_leaves_the_stage_inert()
    {
        var (client, handler) = Client();
        handler.OnJson(HttpMethod.Post, StagePath, StageReply, HttpStatusCode.Created);

        var result = await client.ExecuteWhenAdmittedAsync("session", S_command, () => false);

        result.Should().BeNull();
        AssertOnlyStage(handler);
    }

    [Fact]
    public async Task Authorization_fault_propagates_and_leaves_the_stage_inert()
    {
        var (client, handler) = Client();
        handler.OnJson(HttpMethod.Post, StagePath, StageReply, HttpStatusCode.Created);
        var fault = new InvalidOperationException("Authorization unavailable.");

        Func<Task> execute = () => client.ExecuteWhenAdmittedAsync("session", S_command, () => throw fault);
        var error = await execute.Should().ThrowAsync<InvalidOperationException>();

        error.Which.Should().BeSameAs(fault);
        AssertOnlyStage(handler);
    }

    [Theory]
    [InlineData("""{"operation_id":"other","start_token":"9448b9fe-c4e5-4239-a9b6-f80d408b949e"}""")]
    [InlineData("""{"operation_id":"watch-read","start_token":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("""{"operation_id":"watch-read","start_token":"not-a-uuid"}""")]
    [InlineData("""{"operation_id":"watch-read","start_token":" 9448b9fe-c4e5-4239-a9b6-f80d408b949e"}""")]
    [InlineData("""{"operation_id":"watch-read","start_token":"+448b9fe-c4e5-4239-a9b6-f80d408b949e"}""")]
    [InlineData("""{"operation_id":"watch-read"}""")]
    [InlineData(
        """{"operation_id":"watch-read","start_token":"9448b9fe-c4e5-4239-a9b6-f80d408b949e","start_token":"2f2260b7-d094-4ac1-9202-e2bf4a8de28c"}"""
    )]
    public async Task Invalid_stage_reply_cannot_reach_authorization(string reply)
    {
        var (client, handler) = Client();
        handler.OnJson(HttpMethod.Post, StagePath, reply, HttpStatusCode.Created);

        var authorizationCalls = 0;
        Func<Task> execute = () =>
            client.ExecuteWhenAdmittedAsync(
                "session",
                S_command,
                () =>
                {
                    authorizationCalls++;
                    return false;
                }
            );
        var error = await execute.Should().ThrowAsync<SandboxException>();

        error.Which.Kind.Should().Be(SandboxErrorKind.Protocol);
        error.Which.OperationId.Should().Be("watch-read");
        authorizationCalls.Should().Be(0);
        AssertOnlyStage(handler);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("watch-read")]
    public async Task Duplicate_start_reply_ids_cannot_select_a_result(string firstId)
    {
        var (client, handler) = Client();
        var conflictingIds = Succeeded.Replace(
            "\"operation_id\":\"watch-read\"",
            $"\"operation_id\":\"{firstId}\",\"operation_id\":\"watch-read\"",
            StringComparison.Ordinal
        );
        handler
            .OnJson(HttpMethod.Post, StagePath, StageReply, HttpStatusCode.Created)
            .OnJson(HttpMethod.Post, StartPath, conflictingIds, HttpStatusCode.Accepted);
        RegisterOutput(handler);

        Func<Task> execute = () => client.ExecuteWhenAdmittedAsync("session", S_command, () => true);
        var error = await execute.Should().ThrowAsync<SandboxException>();

        error.Which.Kind.Should().Be(SandboxErrorKind.Protocol);
        error.Which.OperationId.Should().Be("watch-read");
        handler.Requests.Select(r => r.Method).Should().Equal(HttpMethod.Get, HttpMethod.Post, HttpMethod.Post);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task Unsupported_gateway_cannot_fall_back_to_direct_execution(HttpStatusCode status)
    {
        var (client, handler) = Client();
        handler.OnStatus(HttpMethod.Post, StagePath, status);

        Func<Task> execute = () => client.ExecuteWhenAdmittedAsync("session", S_command, UnexpectedAuthorization);
        var error = await execute.Should().ThrowAsync<SandboxException>();

        error.Which.Kind.Should().Be(SandboxErrorKind.Unavailable);
        error.Which.Retryable.Should().BeFalse();
        AssertOnlyStage(handler);
    }

    [Theory]
    [InlineData(false, "session_not_found")]
    [InlineData(true, "operation_not_found")]
    public async Task Structured_missing_session_or_reservation_preserves_gateway_error(bool reachedStart, string code)
    {
        var (client, handler) = Client();
        if (reachedStart)
        {
            handler.OnJson(HttpMethod.Post, StagePath, StageReply, HttpStatusCode.Created);
        }

        handler.OnJson(
            HttpMethod.Post,
            reachedStart ? StartPath : StagePath,
            $$"""{"error_code":"{{code}}"}""",
            HttpStatusCode.NotFound
        );

        Func<Task> execute = () =>
            client.ExecuteWhenAdmittedAsync("session", S_command, reachedStart ? () => true : UnexpectedAuthorization);
        var error = await execute.Should().ThrowAsync<SandboxException>();

        error.Which.Kind.Should().Be(SandboxErrorKind.NotFound);
        error.Which.ErrorCode.Should().Be(code);
        handler.Requests.Count(r => r.Method == HttpMethod.Post).Should().Be(reachedStart ? 2 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_during_handoff_prevents_start(bool beforeAuthorization)
    {
        var (client, handler) = Client();
        using var cancelled = new CancellationTokenSource();
        var authorizationCalls = 0;
        handler.On(
            req =>
                req.Method == HttpMethod.Post
                && req.RequestUri!.AbsolutePath.EndsWith(StagePath, StringComparison.Ordinal),
            _ =>
            {
                if (beforeAuthorization)
                {
                    cancelled.Cancel();
                }

                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(StageReply) };
            }
        );

        Func<Task> execute = () =>
            client.ExecuteWhenAdmittedAsync(
                "session",
                S_command,
                () =>
                {
                    authorizationCalls++;
                    cancelled.Cancel();
                    return true;
                },
                cancelled.Token
            );
        await execute.Should().ThrowAsync<OperationCanceledException>();

        authorizationCalls.Should().Be(beforeAuthorization ? 0 : 1);
        AssertOnlyStage(handler);
    }

    [Fact]
    public async Task Unknown_stage_outcome_cannot_authorize_or_resubmit()
    {
        var (client, handler) = Client();
        handler.On(
            req =>
                req.Method == HttpMethod.Post
                && req.RequestUri!.AbsolutePath.EndsWith(StagePath, StringComparison.Ordinal),
            _ => throw new HttpRequestException("Lost the response")
        );

        Func<Task> execute = () => client.ExecuteWhenAdmittedAsync("session", S_command, UnexpectedAuthorization);
        var error = await execute.Should().ThrowAsync<SandboxException>();

        error.Which.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        error.Which.OperationId.Should().Be("watch-read");
        AssertOnlyStage(handler);
    }

    [Fact]
    public async Task Unknown_start_outcome_does_not_resubmit()
    {
        var (client, handler) = Client();
        handler
            .OnJson(HttpMethod.Post, StagePath, StageReply, HttpStatusCode.Created)
            .On(
                req =>
                    req.Method == HttpMethod.Post
                    && req.RequestUri!.AbsolutePath.EndsWith(StartPath, StringComparison.Ordinal),
                _ => throw new HttpRequestException("Lost the response")
            );

        Func<Task> execute = () => client.ExecuteWhenAdmittedAsync("session", S_command, () => true);
        var error = await execute.Should().ThrowAsync<SandboxException>();

        error.Which.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        error.Which.OperationId.Should().Be("watch-read");
        handler
            .Requests.Where(r => r.Method == HttpMethod.Post)
            .Select(r => r.Uri.AbsolutePath)
            .Should()
            .Equal($"/api/v1/sandboxes/session{StagePath}", $"/api/v1/sandboxes/session{StartPath}");
    }

    private static (SandboxClient Client, FakeGatewayHandler Handler) Client()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient();
        handler.OnJson(
            HttpMethod.Get,
            "/sandboxes/session",
            """{"session_id":"session","container_id":null,"volumes":{"workspace":{"container_path":"/workspace","read_only":false,"id":7}}}"""
        );
        return (client, handler);
    }

    private static void RegisterOutput(FakeGatewayHandler handler) =>
        handler
            .On(
                req => req.RequestUri!.Query.Contains("path=stdout", StringComparison.Ordinal),
                _ => new() { Content = new StringContent("hello") }
            )
            .On(
                req => req.RequestUri!.Query.Contains("path=stderr", StringComparison.Ordinal),
                _ => new() { Content = new StringContent("") }
            );

    private static void RegisterGeneratedOperation(
        FakeGatewayHandler handler,
        Func<string, HttpResponseMessage> startReply
    )
    {
        handler
            .On(
                req =>
                    req.Method == HttpMethod.Post
                    && req.RequestUri!.AbsolutePath.EndsWith("/stage", StringComparison.Ordinal),
                _ =>
                    JsonResponse(
                        StageReply.Replace("watch-read", GeneratedOperationId(handler), StringComparison.Ordinal),
                        HttpStatusCode.Created
                    )
            )
            .On(
                req =>
                    req.Method == HttpMethod.Post
                    && req.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal),
                _ => startReply(GeneratedOperationId(handler))
            )
            .On(req => req.Method == HttpMethod.Delete, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        RegisterOutput(handler);
    }

    private static string GeneratedOperationId(FakeGatewayHandler handler) =>
        JsonNode.Parse(
            handler.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/stage", StringComparison.Ordinal)).Body!
        )!["operation_id"]!.GetValue<string>();

    private static HttpResponseMessage JsonResponse(string body, HttpStatusCode status) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static bool UnexpectedAuthorization() =>
        throw new InvalidOperationException("Authorization must not be called.");

    private static void AssertOnlyStage(FakeGatewayHandler handler) =>
        handler
            .Requests.Where(r => r.Method == HttpMethod.Post)
            .Should()
            .ContainSingle()
            .Which.Uri.AbsolutePath.Should()
            .EndWith(StagePath);
}
