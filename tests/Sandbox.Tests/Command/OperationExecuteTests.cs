using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace AchieveAi.LmDotnetTools.Sandbox.Tests.Command;

/// <summary>
/// Wire-level tests for <see cref="SandboxClient.ExecuteAsync"/> against the gateway's direct
/// operations API (ADR 0031 / issue #119): <c>POST .../operations</c> submit, the bounded poll of
/// <c>GET .../operations/{operation_id}</c>, and the terminal stdout/stderr download through
/// <c>GET .../files/{mount_id}</c>. Every test registers the workspace-mount-resolution route first
/// (<see cref="RegisterWorkspaceMount"/>) since <see cref="SandboxClient.ExecuteAsync"/> resolves the
/// mount id before submitting.
/// </summary>
public sealed class OperationExecuteTests
{
    private static void RegisterWorkspaceMount(FakeGatewayHandler handler, string sessionId, long mountId) =>
        handler.On(
            req =>
                req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith($"/sandboxes/{sessionId}", StringComparison.Ordinal),
            _ =>
                Json(
                    "{\"session_id\":\""
                        + sessionId
                        + "\",\"container_id\":null,\"volumes\":{\"workspace\":{\"container_path\":\"/workspace\",\"read_only\":false,\"id\":"
                        + mountId
                        + "}}}"
                )
        );

    private static void RegisterSubmit(
        FakeGatewayHandler handler,
        string json,
        HttpStatusCode status = HttpStatusCode.Accepted
    ) =>
        handler.On(
            req =>
                req.Method == HttpMethod.Post
                && req.RequestUri!.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal),
            _ => Json(json, status)
        );

    private static void RegisterPoll(FakeGatewayHandler handler, string operationId, string json) =>
        handler.On(
            req =>
                req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith($"/operations/{operationId}", StringComparison.Ordinal),
            _ => Json(json)
        );

    private static void RegisterDownload(FakeGatewayHandler handler, string pathMarker, string content) =>
        handler.On(
            req => req.Method == HttpMethod.Get && req.RequestUri!.Query.Contains(pathMarker, StringComparison.Ordinal),
            _ => Text(content)
        );

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };

    [Fact]
    public async Task ExecuteAsync_SubmitAccepted_ThenPollSucceeded_ReturnsExitZeroAndExactOutput()
    {
        const string sessionId = "sess-1";
        const string operationId = "op-1";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 7);
        RegisterSubmit(handler, $$"""{"operation_id":"{{operationId}}","status":"running"}""");
        RegisterPoll(
            handler,
            operationId,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":7,\"stdout_path\":\".sbx/op-1/stdout\",\"stderr_path\":\".sbx/op-1/stderr\"}}"
        );
        RegisterDownload(handler, "stdout", "hello-exact");
        RegisterDownload(handler, "stderr", "");

        var command = new SandboxCommand(["echo", "hello-exact"], operationId: operationId);
        var result = await client.ExecuteAsync(sessionId, command);

        result.ExitCode.Should().Be(0);
        result.StandardOutput.Should().Be("hello-exact");
        result.StandardError.Should().Be("");
        result.OperationId.Should().Be(operationId);
    }

    [Fact]
    public async Task ExecuteAsync_UsesPerCommandEnvironmentOutputCapAndTimeout()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, "session", 7);
        RegisterSubmit(
            handler,
            """{"operation_id":"limits","status":"succeeded","exit_code":0,"artifacts":{"mount_id":7,"stdout_path":"stdout","stderr_path":"stderr"}}""",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "stdout", "AQID");
        RegisterDownload(handler, "stderr", "");
        await client.ExecuteAsync(
            "session",
            new SandboxCommand(["python3", "-I"], operationId: "limits")
            {
                Environment = new Dictionary<string, string> { ["PATH"] = "/usr/local/bin" },
                MaxOutputBytes = 11_188_908,
                ExecutionTimeout = TimeSpan.FromSeconds(15),
            }
        );
        var submit = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        submit.Uri.AbsolutePath.Should().Be("/api/v1/sandboxes/session/operations");
        using var body = JsonDocument.Parse(submit.Body!);
        body.RootElement.TryGetProperty("start_token", out _).Should().BeFalse();
        body.RootElement.GetProperty("env").GetProperty("PATH").GetString().Should().Be("/usr/local/bin");
        body.RootElement.GetProperty("max_output_bytes").GetInt64().Should().Be(11_188_908);
        body.RootElement.GetProperty("timeout_secs").GetInt64().Should().Be(15);
    }

    [Fact]
    public async Task ExecuteAsync_ExplicitOutputCapAlsoBoundsCombinedArtifactDownloads()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, "session", 7);
        RegisterSubmit(
            handler,
            """{"operation_id":"cap","status":"succeeded","exit_code":0,"artifacts":{"mount_id":7,"stdout_path":"stdout","stderr_path":"stderr"}}""",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "stdout", "abc");
        RegisterDownload(handler, "stderr", "def");
        var act = () =>
            client.ExecuteAsync("session", new SandboxCommand(["echo"], operationId: "cap") { MaxOutputBytes = 5 });
        (await act.Should().ThrowAsync<SandboxException>()).Which.IsDirectReadCapExceeded.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteBytesAsync_PreservesNonUtf8OutputAndCallerOwnedRecord()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, "session", 7);
        RegisterSubmit(
            handler,
            """{"operation_id":"binary","status":"succeeded","exit_code":0,"artifacts":{"mount_id":7,"stdout_path":"stdout","stderr_path":"stderr"}}""",
            HttpStatusCode.OK
        );
        byte[] expected = [0, 255, 128, 1];
        handler.On(
            req => req.Method == HttpMethod.Get && req.RequestUri!.Query.Contains("stdout", StringComparison.Ordinal),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(expected) }
        );
        RegisterDownload(handler, "stderr", "");
        var result = await client.ExecuteBytesAsync("session", new SandboxCommand(["python3"], operationId: "binary"));
        result.StandardOutput.Should().Equal(expected);
        result.StandardError.Should().BeEmpty();
        result.OperationRecordReleased.Should().BeFalse();
        handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task ExecuteAsync_SubmitReturnsTerminalImmediately_DoesNotPoll()
    {
        const string sessionId = "sess-2";
        const string operationId = "op-2";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 3);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":3,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "replayed");
        RegisterDownload(handler, "path=err", "");

        var command = new SandboxCommand(["echo", "hi"], operationId: operationId);
        var result = await client.ExecuteAsync(sessionId, command);

        result.ExitCode.Should().Be(0);
        result.StandardOutput.Should().Be("replayed");
        // An idempotent-replay 200 answers the submit with a terminal snapshot directly, so the SDK
        // never issues a follow-up poll GET.
        handler
            .Requests.Should()
            .NotContain(r =>
                r.Method == HttpMethod.Get
                && r.Uri.AbsolutePath.EndsWith($"/operations/{operationId}", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task ExecuteAsync_TerminalFailed_ReturnsNonZeroExitAndCapturedStderr()
    {
        const string sessionId = "sess-3";
        const string operationId = "op-3";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 5);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"failed\",\"exit_code\":7,\"artifacts\":{\"mount_id\":5,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "boom");

        var command = new SandboxCommand(["false"], operationId: operationId);
        var result = await client.ExecuteAsync(sessionId, command);

        result.ExitCode.Should().Be(7);
        result.StandardOutput.Should().Be("");
        result.StandardError.Should().Be("boom");
    }

    [Fact]
    public async Task ExecuteAsync_SubmitIdempotencyConflict_ThrowsConflict()
    {
        const string sessionId = "sess-4";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(
            handler,
            """{"error":"conflict","error_code":"idempotency_conflict"}""",
            HttpStatusCode.Conflict
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["echo", "hi"], operationId: "op-4"));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.Conflict);
    }

    [Fact]
    public async Task ExecuteAsync_SubmitOperationApiUnavailable_ThrowsUnavailable()
    {
        const string sessionId = "sess-5";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(
            handler,
            """{"error":"agent too old","error_code":"operation_api_unavailable"}""",
            HttpStatusCode.FailedDependency
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["echo", "hi"], operationId: "op-5"));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.Unavailable);
    }

    [Fact]
    public async Task ExecuteAsync_SubmitWorkspaceRequired_ThrowsWorkspaceRequired()
    {
        const string sessionId = "sess-6";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(
            handler,
            """{"error":"no writable workspace","error_code":"workspace_required"}""",
            HttpStatusCode.Conflict
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["echo", "hi"], operationId: "op-6"));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.WorkspaceRequired);
    }

    [Fact]
    public async Task ExecuteAsync_TerminalTimedOut_ThrowsExecutionTimeout()
    {
        const string sessionId = "sess-7";
        const string operationId = "op-7";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(handler, $$"""{"operation_id":"{{operationId}}","status":"timed_out"}""", HttpStatusCode.OK);

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["sleep", "999"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.ExecutionTimeout);
    }

    [Fact]
    public async Task ExecuteAsync_TerminalOutputLimitExceeded_ThrowsOutputLimitExceeded()
    {
        const string sessionId = "sess-8";
        const string operationId = "op-8";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(
            handler,
            $$"""{"operation_id":"{{operationId}}","status":"output_limit_exceeded"}""",
            HttpStatusCode.OK
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["yes"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>())
            .Which.Kind.Should()
            .Be(SandboxErrorKind.OutputLimitExceeded);
    }

    [Fact]
    public async Task ExecuteAsync_UnrecognizedTerminalStatus_ThrowsProtocol()
    {
        const string sessionId = "sess-9";
        const string operationId = "op-9";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(
            handler,
            $$"""{"operation_id":"{{operationId}}","status":"quantum_superposition"}""",
            HttpStatusCode.OK
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["echo", "hi"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.Protocol);
    }

    [Fact]
    public async Task ExecuteAsync_SuppliedOperationId_IsEchoedInSubmitBody_PollUrl_AndResult()
    {
        const string sessionId = "sess-10";
        const string operationId = "custom-op-123";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 9);
        RegisterSubmit(handler, $$"""{"operation_id":"{{operationId}}","status":"running"}""");
        RegisterPoll(
            handler,
            operationId,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":9,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}"
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "");

        var command = new SandboxCommand(["echo", "hi"], operationId: operationId);
        var result = await client.ExecuteAsync(sessionId, command);

        result.OperationId.Should().Be(operationId);
        handler
            .Requests.Should()
            .Contain(r =>
                r.Method == HttpMethod.Post
                && r.Body != null
                && r.Body.Contains($"\"operation_id\":\"{operationId}\"", StringComparison.Ordinal)
            );
        handler
            .Requests.Should()
            .Contain(r =>
                r.Method == HttpMethod.Get
                && r.Uri.AbsolutePath.EndsWith($"/operations/{operationId}", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task ExecuteAsync_SubmitError_DoesNotLeakGatewayErrorMessage()
    {
        // The gateway's free-text `error` message can carry captured/credential material; the SDK must
        // surface only the closed-vocabulary `error_code`, never the message.
        const string sessionId = "sess-leak";
        const string sentinel = "sk-sandbox-op-secret-9f3a1c";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(
            handler,
            "{\"error\":\"" + sentinel + "\",\"code\":409,\"error_code\":\"idempotency_conflict\",\"retryable\":false}",
            HttpStatusCode.Conflict
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["echo", "hi"], operationId: "op-leak"));

        var exception = await act.Should().ThrowAsync<SandboxException>();
        exception.Which.Kind.Should().Be(SandboxErrorKind.Conflict);
        exception.Which.Message.Should().NotContain(sentinel);
        exception.Which.ToString().Should().NotContain(sentinel);
    }

    [Theory]
    // The gateway reports `failed` with NO exit_code for a command rejected before it spawned (PATH miss,
    // policy refusal), killed by a signal (gateway-types operation.rs OperationOutcome::Failed), or one the OS
    // refused to run (#198, error_code executable_not_runnable). Each is a coherent answer, so the SDK must not
    // fabricate an exit code or call it Protocol: it classifies by the closed-vocabulary error_code. The
    // free-text `error` is gateway-controlled, so a secret-like marker planted there must never reach Message or
    // ToString (ADR 0001). Verbatim status shape (api/operations.rs status_response), on the submit response and
    // on a later poll.
    [InlineData(null, SandboxErrorKind.OperationFailed, false)]
    [InlineData(null, SandboxErrorKind.OperationFailed, true)]
    [InlineData("executable_not_runnable", SandboxErrorKind.ExecutableNotRunnable, false)]
    [InlineData("executable_not_runnable", SandboxErrorKind.ExecutableNotRunnable, true)]
    public async Task ExecuteAsync_FailedWithoutExitCode_ClassifiesByCode_ButNeverCopiesTheGatewayError(
        string? errorCode,
        SandboxErrorKind kind,
        bool viaPoll
    )
    {
        const string Sentinel = "sk-live-SENTINEL-0123456789";
        const string sessionId = "sess-noexit";
        const string operationId = "op-noexit";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        var failed =
            "{\"operation_id\":\""
            + operationId
            + "\",\"status\":\"failed\",\"created_at\":\"2026-10-09T00:00:00Z\",\"stdout_bytes\":0,\"stderr_bytes\":0,"
            + "\"error\":\"child was terminated; token="
            + Sentinel
            + "\""
            + (errorCode is null ? string.Empty : ",\"error_code\":\"" + errorCode + "\"")
            + ",\"artifacts\":{\"mount_id\":1,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}";
        if (viaPoll)
        {
            RegisterSubmit(handler, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
            RegisterPoll(handler, operationId, failed);
        }
        else
        {
            RegisterSubmit(handler, failed, HttpStatusCode.OK);
        }

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["./tool.sh"], operationId: operationId));

        var thrown = (await act.Should().ThrowAsync<SandboxException>()).Which;
        thrown.Kind.Should().Be(kind);
        thrown.ErrorCode.Should().Be(errorCode);
        thrown.OperationId.Should().Be(operationId);
        thrown.Message.Should().NotContain(Sentinel);
        thrown.ToString().Should().NotContain(Sentinel);
        if (errorCode is not null)
        {
            thrown.Message.Should().Contain(errorCode);
        }
    }

    [Fact]
    public async Task ExecuteAsync_PollReportsCancelled_ThrowsOperationFailed()
    {
        const string sessionId = "sess-cancelled";
        const string operationId = "op-cancelled";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(handler, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
        RegisterPoll(
            handler,
            operationId,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"cancelled\",\"stdout_bytes\":0,\"stderr_bytes\":0,\"error\":\"operation was cancelled\"}"
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["sleep", "5"], operationId: operationId));

        var thrown = (await act.Should().ThrowAsync<SandboxException>()).Which;
        thrown
            .Kind.Should()
            .Be(SandboxErrorKind.OperationFailed, "cancelled is a gateway outcome, not an unknown status");
        thrown.OperationId.Should().Be(operationId);
    }

    [Fact]
    public async Task ExecuteAsync_PollReportsInternalFailure_ThrowsOperationFailedLikeTheStreamPath()
    {
        const string sessionId = "sess-internal";
        const string operationId = "op-internal";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(handler, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
        RegisterPoll(
            handler,
            operationId,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"internal_failure\",\"stdout_bytes\":0,\"stderr_bytes\":0}"
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["true"], operationId: operationId));

        var thrown = (await act.Should().ThrowAsync<SandboxException>()).Which;
        thrown
            .Kind.Should()
            .Be(
                SandboxErrorKind.OperationFailed,
                "internal_failure is a coherent gateway outcome (the stream path already maps it so), not a malformed response"
            );
        thrown.OperationId.Should().Be(operationId);
    }

    [Fact]
    public async Task ExecuteAsync_PollDeadlineElapses_ThrowsExecutionTimeout()
    {
        const string sessionId = "sess-stuck";
        const string operationId = "op-stuck";
        // A short client-side execution ceiling so the poll deadline (ExecutionTimeout + grace) elapses fast.
        var (client, handler) = TestSupport.CreateBorrowedClient(executionTimeout: TimeSpan.FromMilliseconds(150));
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        // The submit and every poll report the operation still `running`: it never terminalizes, so the
        // SDK's own poll deadline must fire and surface ExecutionTimeout.
        RegisterSubmit(handler, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
        RegisterPoll(handler, operationId, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["sleep", "999"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.ExecutionTimeout);
    }

    [Fact]
    public async Task ExecuteAsync_PerCommandTimeoutLongerThanClientDefault_KeepsPollingUntilTerminal()
    {
        const string sessionId = "sess-long";
        const string operationId = "op-long";
        // Client default deadline = 150ms + 1s grace. The command asks the gateway for 30s and finishes
        // after ~1.4s, so polling bounded by the client default would throw ExecutionTimeout.
        var (client, handler) = TestSupport.CreateBorrowedClient(executionTimeout: TimeSpan.FromMilliseconds(150));
        RegisterWorkspaceMount(handler, sessionId, mountId: 7);
        RegisterSubmit(handler, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        handler.On(
            req =>
                req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith($"/operations/{operationId}", StringComparison.Ordinal),
            _ =>
                Json(
                    clock.Elapsed < TimeSpan.FromMilliseconds(1_400)
                        ? "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}"
                        : "{\"operation_id\":\""
                            + operationId
                            + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":7,\"stdout_path\":\"stdout\",\"stderr_path\":\"stderr\"}}"
                )
        );
        RegisterDownload(handler, "stdout", "done");
        RegisterDownload(handler, "stderr", "");

        var result = await client.ExecuteAsync(
            sessionId,
            new SandboxCommand(["sleep", "1"], operationId: operationId) { ExecutionTimeout = TimeSpan.FromSeconds(30) }
        );

        result.ExitCode.Should().Be(0);
        result.StandardOutput.Should().Be("done");
    }

    [Fact]
    public async Task ExecuteAsync_SnapshotForDifferentOperation_ThrowsProtocol()
    {
        const string sessionId = "sess-corr";
        const string operationId = "op-corr";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        // A well-formed terminal snapshot, but for a DIFFERENT operation id than we submitted (a proxy /
        // gateway stitching in another operation's response) — it must not be attributed to this command.
        RegisterSubmit(
            handler,
            "{\"operation_id\":\"someone-elses-op\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":1,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["echo", "hi"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.Protocol);
    }

    [Fact]
    public async Task ExecuteAsync_TerminalSnapshotWithNullArtifactPath_ThrowsProtocol()
    {
        const string sessionId = "sess-art";
        const string operationId = "op-art";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        // Correlated correctly and terminal, but a null stdout_path — must map to Protocol, not throw a raw
        // ArgumentNullException inside Uri.EscapeDataString when the artifact download is attempted.
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":1,\"stdout_path\":null,\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["echo", "hi"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.Protocol);
    }

    [Fact]
    public async Task ExecuteAsync_SucceededWithNullExitCode_ThrowsProtocol()
    {
        const string sessionId = "sess-noexit-ok";
        const string operationId = "op-noexit-ok";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        // A `succeeded` status carrying NO exit_code is malformed — the SDK must not silently read it as a
        // false exit 0, but surface Protocol.
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"artifacts\":{\"mount_id\":1,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["echo", "hi"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.Kind.Should().Be(SandboxErrorKind.Protocol);
    }

    [Fact]
    public async Task ExecuteAsync_HostileArgvTokens_AreSentVerbatimAsSeparateArgs_NeverConcatenated()
    {
        const string sessionId = "sess-argv";
        const string operationId = "op-argv";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 2);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":2,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "");

        // Every metacharacter a shell would act on, in ONE argument. The predecessor design POSIX-quoted
        // argv into a `sh -c` string, where a quoting bug meant command injection; the shipped design
        // sends a structured argv vector to the gateway's operations API and never builds a command line
        // at all. That is what makes this token harmless — so assert the STRUCTURE, which is the actual
        // safety property, rather than the quoting of a string that is no longer produced.
        const string hostile = "'; rm -rf / #$(whoami)`id`\n&& echo pwned || true |cat";

        var result = await client.ExecuteAsync(
            sessionId,
            new SandboxCommand(["git", "commit", "-m", hostile], operationId: operationId)
        );

        result.ExitCode.Should().Be(0);

        var submit = handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
        );
        using var body = JsonDocument.Parse(submit.Body!);
        // The executable is its own field; the remaining tokens are a JSON array, each one an exact,
        // independently-delimited element. Nothing is joined with a space, and no shell is named.
        body.RootElement.GetProperty("executable").GetString().Should().Be("git");
        var args = body.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()).ToArray();
        args.Should().Equal("commit", "-m", hostile);
        // Belt and braces: no flattened command line anywhere in the request — had the SDK joined the
        // argv into one string (the predecessor's `sh -c` shape), the hostile token would appear glued
        // to its neighbours rather than standing alone as its own array element.
        submit.Body!.Contains("-m '", StringComparison.Ordinal).Should().BeFalse();
        submit.Body.Contains("commit -m", StringComparison.Ordinal).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_ExecutionTimeout_OverridesTheOptionsTimeoutSecsForThatOperation()
    {
        const string sessionId = "sess-cmd-timeout";
        const string operationId = "op-cmd-timeout";
        // Client-wide ceiling of 5 minutes; this one operation is allowed 11.
        var (client, handler) = TestSupport.CreateBorrowedClient(executionTimeout: TimeSpan.FromMinutes(5));
        RegisterWorkspaceMount(handler, sessionId, mountId: 2);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":2,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "");

        _ = await client.ExecuteAsync(
            sessionId,
            new SandboxCommand(["python3", "setup.py"], operationId: operationId)
            {
                ExecutionTimeout = TimeSpan.FromMinutes(11),
            }
        );

        var submit = handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
        );
        using var body = JsonDocument.Parse(submit.Body!);
        body.RootElement.GetProperty("timeout_secs").GetInt64().Should().Be(660);
    }

    [Fact]
    public async Task ExecuteAsync_NoExecutionTimeout_SendsTheOptionsTimeoutSecs()
    {
        const string sessionId = "sess-opt-timeout";
        const string operationId = "op-opt-timeout";
        var (client, handler) = TestSupport.CreateBorrowedClient(executionTimeout: TimeSpan.FromMinutes(5));
        RegisterWorkspaceMount(handler, sessionId, mountId: 2);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":2,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "");

        _ = await client.ExecuteAsync(sessionId, new SandboxCommand(["git", "status"], operationId: operationId));

        var submit = handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
        );
        using var body = JsonDocument.Parse(submit.Body!);
        body.RootElement.GetProperty("timeout_secs").GetInt64().Should().Be(300);
    }

    [Fact]
    public async Task ExecuteAsync_PollDeadline_UsesThePerCommandExecutionTimeout()
    {
        const string sessionId = "sess-stuck-cmd";
        const string operationId = "op-stuck-cmd";
        // The first running poll crosses the command's 1.15 s deadline, but not the client's 5 s deadline.
        // A second-poll success is the causal counterexample if the wrong clock or timeout is used.
        var clock = new PollTimeProvider();
        var handler = new FakeGatewayHandler();
        using var http = new HttpClient(handler);
        using var client = new SandboxClient(
            new SandboxClientOptions(
                TestSupport.NewLoopbackAddress(),
                "app-1",
                TestSupport.ValidSecret,
                TimeSpan.FromSeconds(4),
                TimeSpan.FromSeconds(30)
            ),
            http
        )
        {
            TransportClock = clock,
        };
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(handler, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
        var polls = 0;
        handler.On(
            request =>
                request.Method == HttpMethod.Get
                && request.RequestUri!.AbsolutePath.EndsWith("/operations/" + operationId, StringComparison.Ordinal),
            _ =>
            {
                polls++;
                if (polls == 1)
                {
                    clock.Advance(TimeSpan.FromSeconds(2));
                }
                var body =
                    polls == 1
                        ? "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}"
                        : "{\"operation_id\":\""
                            + operationId
                            + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":1,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            }
        );
        RegisterDownload(handler, "path=out", "second-poll fallback");
        RegisterDownload(handler, "path=err", "");

        var act = () =>
            client.ExecuteAsync(
                sessionId,
                new SandboxCommand(["sleep", "999"], operationId: operationId)
                {
                    ExecutionTimeout = TimeSpan.FromMilliseconds(150),
                }
            );
        var error = (await act.Should().ThrowAsync<SandboxException>()).Which;
        error.Kind.Should().Be(SandboxErrorKind.ExecutionTimeout);
        error.OperationId.Should().Be(operationId);
        polls.Should().Be(1);
        handler.Requests.Count(r => r.Method == HttpMethod.Post).Should().Be(1);
        handler
            .Requests.Should()
            .NotContain(r =>
                r.Method == HttpMethod.Delete || r.Uri.AbsolutePath.Contains("/files/", StringComparison.Ordinal)
            );
    }

    private sealed class PollTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan amount) => _utcNow += amount;

        // UTC moves only at the scripted gateway event; transport budgets retain real, valid timers.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime, period);
    }

    [Fact]
    public async Task ExecuteAsync_Environment_IsSentAsTheEnvOverlayOfTheSubmitBody()
    {
        const string sessionId = "sess-env";
        const string operationId = "op-env";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 2);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":2,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "");

        _ = await client.ExecuteAsync(
            sessionId,
            new SandboxCommand(["git", "status"], operationId: operationId)
            {
                Environment = new Dictionary<string, string>
                {
                    ["GIT_CONFIG_COUNT"] = "1",
                    ["GIT_CONFIG_KEY_0"] = "safe.directory",
                    ["GIT_CONFIG_VALUE_0"] = "*",
                },
            }
        );

        var submit = handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
        );
        using var body = JsonDocument.Parse(submit.Body!);
        var env = body.RootElement.GetProperty("env");
        env.GetProperty("GIT_CONFIG_COUNT").GetString().Should().Be("1");
        env.GetProperty("GIT_CONFIG_KEY_0").GetString().Should().Be("safe.directory");
        env.GetProperty("GIT_CONFIG_VALUE_0").GetString().Should().Be("*");
        env.EnumerateObject().Should().HaveCount(3);
    }

    [Fact]
    public async Task ExecuteAsync_NoEnvironment_OmitsTheEnvFieldSoTheGatewayDefaultsIt()
    {
        const string sessionId = "sess-noenv";
        const string operationId = "op-noenv";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 2);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":2,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "");

        _ = await client.ExecuteAsync(sessionId, new SandboxCommand(["git", "status"], operationId: operationId));

        var submit = handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
        );
        using var body = JsonDocument.Parse(submit.Body!);
        body.RootElement.TryGetProperty("env", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_EmptyEnvironment_OmitsTheEnvFieldLikeNoEnvironment()
    {
        const string sessionId = "sess-emptyenv";
        const string operationId = "op-emptyenv";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 2);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":2,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "");

        _ = await client.ExecuteAsync(
            sessionId,
            new SandboxCommand(["git", "status"], operationId: operationId)
            {
                Environment = new Dictionary<string, string>(),
            }
        );

        var submit = handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
        );
        using var body = JsonDocument.Parse(submit.Body!);
        body.RootElement.TryGetProperty("env", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_CallerCancelsDuringPoll_ThrowsOperationCanceled_NotSandboxException()
    {
        const string sessionId = "sess-cancel";
        const string operationId = "op-cancel";
        // A long execution ceiling so the SDK's own poll deadline can never be what ends this wait —
        // only the caller's cancellation can, which is exactly the distinction under test.
        var (client, handler) = TestSupport.CreateBorrowedClient(executionTimeout: TimeSpan.FromMinutes(10));
        using var cts = new CancellationTokenSource();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(handler, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
        // The operation never terminalizes; the first poll trips the caller's cancellation.
        handler.On(
            req =>
                req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith($"/operations/{operationId}", StringComparison.Ordinal),
            _ =>
            {
                cts.Cancel();
                return Json("{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
            }
        );

        var act = () =>
            client.ExecuteAsync(sessionId, new SandboxCommand(["sleep", "999"], operationId: operationId), cts.Token);

        // ExecuteAsync runs its OWN poll loop (its own Task.Delay and deadline), a different code path
        // from the lifecycle calls — caller cancellation must still surface unwrapped here.
        var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
        thrown.Which.Should().NotBeOfType<SandboxException>();
    }

    [Fact]
    public async Task ExecuteAsync_TransportTimeoutDuringPoll_IsTransportTimeout_AndNeverResubmitsTheCommand()
    {
        const string sessionId = "sess-lost";
        const string operationId = "op-lost";
        // Transport budget far shorter than the execution ceiling: the poll's HTTP request wedges and
        // blows the transport deadline while the gateway is still (as far as anyone knows) running the
        // command. This is the "long execution / short transport" outcome.
        var (client, handler) = TestSupport.CreateBorrowedClient(
            transportTimeout: TimeSpan.FromMilliseconds(150),
            executionTimeout: TimeSpan.FromMinutes(10)
        );
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        RegisterSubmit(handler, "{\"operation_id\":\"" + operationId + "\",\"status\":\"running\"}");
        handler.OnHang(req =>
            req.Method == HttpMethod.Get
            && req.RequestUri!.AbsolutePath.EndsWith($"/operations/{operationId}", StringComparison.Ordinal)
        );

        var act = () =>
            client.ExecuteAsync(sessionId, new SandboxCommand(["make", "release"], operationId: operationId));

        var thrown = await act.Should().ThrowAsync<SandboxException>();
        thrown.Which.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        // The recovery key is on the exception, so the caller can re-poll the SAME operation instead of
        // running a side-effecting command a second time.
        thrown.Which.OperationId.Should().Be(operationId);
        // The load-bearing assertion: a lost poll must never make the SDK re-send the submit. Exactly one
        // POST .../operations left the client, so the command was submitted once.
        handler
            .Requests.Count(r =>
                r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
            )
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_SubmitResponseLost_CarriesTheGeneratedOperationId_SoTheCommandStaysRecoverable()
    {
        const string sessionId = "sess-lostsubmit";
        var (client, handler) = TestSupport.CreateBorrowedClient(transportTimeout: TimeSpan.FromMilliseconds(150));
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        // The submit reaches the gateway but its response never comes back — the genuinely ambiguous case:
        // the command may already be running.
        handler.OnHang(req =>
            req.Method == HttpMethod.Post
            && req.RequestUri!.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
        );

        // Deliberately NO caller-supplied operation id: the SDK generated one and put it on the wire, so the
        // exception is the ONLY place that id is ever surfaced. Without it the caller cannot re-poll and is
        // left with a side-effecting command it can neither observe nor safely re-run.
        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["git", "push"]));

        var thrown = await act.Should().ThrowAsync<SandboxException>();
        thrown.Which.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        thrown.Which.OperationId.Should().NotBeNullOrEmpty();
        // And it is the SAME id that went out on the wire, not a fresh one minted for the message.
        var submit = handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
        );
        submit
            .Body!.Contains($"\"operation_id\":\"{thrown.Which.OperationId}\"", StringComparison.Ordinal)
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_SubmitRejectedByGateway_CarriesTheOperationId()
    {
        const string sessionId = "sess-rejected";
        const string operationId = "op-rejected";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 1);
        // A gateway 5xx on submit is ambiguous in the same way a lost response is (the operation may or may
        // not have been created), so it must carry the recovery handle on the SAME exception type.
        RegisterSubmit(handler, """{"error":"boom","error_code":"internal"}""", HttpStatusCode.InternalServerError);

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["git", "push"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.OperationId.Should().Be(operationId);
    }

    [Fact]
    public async Task ExecuteAsync_SubmitCannotReachGateway_CarriesTheOperationId()
    {
        const string sessionId = "sess-unreachable";
        const string operationId = "op-unreachable";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 2);
        // A submit that never reaches the gateway is the MOST ambiguous exit of all: the SDK cannot know
        // whether the connection died before or after the operation was created, so the recovery handle is
        // the caller's only way to find out. A transport fault is not a response, so this arrives as an
        // HttpRequestException rather than a status code.
        handler.On(
            req =>
                req.Method == HttpMethod.Post
                && req.RequestUri!.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal),
            _ => throw new HttpRequestException("connection reset by peer")
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["git", "push"], operationId: operationId));

        var thrown = await act.Should().ThrowAsync<SandboxException>();
        thrown.Which.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        thrown.Which.OperationId.Should().Be(operationId);
    }

    [Fact]
    public async Task ExecuteAsync_PollRejectedByGateway_CarriesTheOperationId()
    {
        const string sessionId = "sess-poll-rejected";
        const string operationId = "op-poll-rejected";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 4);
        RegisterSubmit(handler, $$"""{"operation_id":"{{operationId}}","status":"running"}""");
        // The command IS running by now, so a 5xx on the poll leaves it strictly in flight — losing the id
        // here would strand a command the caller knows exists but can no longer address.
        handler.On(
            req =>
                req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith($"/operations/{operationId}", StringComparison.Ordinal),
            _ => Json("""{"error":"boom","error_code":"internal"}""", HttpStatusCode.InternalServerError)
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["git", "push"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.OperationId.Should().Be(operationId);
    }

    [Fact]
    public async Task ExecuteAsync_ArtifactDownloadRejectedByGateway_CarriesTheOperationId()
    {
        const string sessionId = "sess-artifact-rejected";
        const string operationId = "op-artifact-rejected";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 9);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":9,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        // The command has already RUN — only fetching its recorded stdout failed. The caller must still be
        // able to re-address the operation to collect the output it cannot see, so this exit carries the id
        // exactly like the submit and poll exits do.
        handler.On(
            req => req.Method == HttpMethod.Get && req.RequestUri!.Query.Contains("path=out", StringComparison.Ordinal),
            _ => Json("""{"error":"artifact unavailable","error_code":"internal"}""", HttpStatusCode.ServiceUnavailable)
        );

        var act = () => client.ExecuteAsync(sessionId, new SandboxCommand(["make"], operationId: operationId));

        (await act.Should().ThrowAsync<SandboxException>()).Which.OperationId.Should().Be(operationId);
    }

    [Fact]
    public async Task ExecuteAsync_CombinedOutput_IsStandardOutputThenStandardError()
    {
        const string sessionId = "sess-combined";
        const string operationId = "op-combined";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 6);
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + operationId
                + "\",\"status\":\"failed\",\"exit_code\":1,\"artifacts\":{\"mount_id\":6,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "compiling...\n");
        RegisterDownload(handler, "path=err", "error: boom\n");

        var result = await client.ExecuteAsync(sessionId, new SandboxCommand(["make"], operationId: operationId));

        // Documented as stdout THEN stderr, plainly concatenated with no separator, ordering marker, or
        // real-time interleaving — a caller that prints CombinedOutput must get exactly this.
        result.CombinedOutput.Should().Be("compiling...\nerror: boom\n");
    }

    [Fact]
    public async Task ExecuteAsync_CanonicalizesOperationId_SubmitsAndCorrelatesTrimmedForm()
    {
        const string sessionId = "sess-canon";
        const string canonical = "op-canon";
        var (client, handler) = TestSupport.CreateBorrowedClient();
        RegisterWorkspaceMount(handler, sessionId, mountId: 4);
        // The gateway trims and echoes the canonical id; the SDK must submit AND correlate the same trimmed
        // value (had it submitted the untrimmed "  op-canon  ", correlation against this echo would fail).
        RegisterSubmit(
            handler,
            "{\"operation_id\":\""
                + canonical
                + "\",\"status\":\"succeeded\",\"exit_code\":0,\"artifacts\":{\"mount_id\":4,\"stdout_path\":\"out\",\"stderr_path\":\"err\"}}",
            HttpStatusCode.OK
        );
        RegisterDownload(handler, "path=out", "");
        RegisterDownload(handler, "path=err", "");

        var result = await client.ExecuteAsync(
            sessionId,
            new SandboxCommand(["echo", "hi"], operationId: "  op-canon  ")
        );

        result.OperationId.Should().Be(canonical);
        handler
            .Requests.Should()
            .Contain(r =>
                r.Method == HttpMethod.Post
                && r.Body != null
                && r.Body.Contains("\"operation_id\":\"" + canonical + "\"", StringComparison.Ordinal)
                && !r.Body.Contains("  op-canon  ", StringComparison.Ordinal)
            );
    }
}
