using System.Text;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmAgentInfra.Sandbox;
using AchieveAi.LmDotnetTools.LmTestUtils.Logging;
using CodeReviewDaemon.Sample.Configuration;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using CodeReviewDaemon.Sample.Workspace.Sandbox;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>
/// <see cref="SandboxSessionAdapter"/> replaced the daemon's hand-rolled sandbox command/file protocol
/// (the deleted <c>SandboxOrchestrator</c> + <c>SandboxFileSystem</c> + <c>PosixShell</c>) with pure
/// mapping onto the typed Sandbox SDK's <c>SandboxClient</c> (#192). These tests drive the adapter
/// through a real <c>SandboxClient</c> over a <see cref="ScriptedSandboxGateway"/> that speaks the SDK's
/// public wire protocol, and pin every observable contract the daemon depends on: the real captured exit
/// code and stdout/stderr, the PR #121 H4 output cap, the per-command timeout surfacing as a
/// <see cref="TimeoutException"/>, read-missing → <see cref="SandboxFileRead.Missing"/>, read-over-ceiling →
/// <see cref="SandboxFileRead.Refused"/>, write-failure → <see cref="IOException"/>,
/// and list-missing → empty (dotfiles and NUL-embedded names preserved).
/// </summary>
public sealed class SandboxSessionAdapterTests
{
    private const string Gateway = "http://127.0.0.1:8080";
    private const string Session = "sess-1";

    private static SandboxSessionAdapter CreateAdapter(
        HttpMessageHandler gateway,
        SandboxLimits? limits = null,
        TimeProvider? commandClock = null,
        ILogger<SandboxSessionAdapter>? logger = null
    ) =>
        new(
            Gateway,
            Session,
            logger ?? NullLogger<SandboxSessionAdapter>.Instance,
            new SandboxCredential("codereview-daemon", string.Empty),
            limits,
            gateway
        )
        {
            CommandClock = commandClock ?? TimeProvider.System,
        };

    [Fact]
    public async Task RunAsync_returns_the_real_captured_exit_code_and_streams()
    {
        var gateway = new ScriptedSandboxGateway
        {
            CommandExitCode = 3,
            CommandStdout = "on stdout\n",
            CommandStderr = "on stderr\n",
        };
        await using var adapter = CreateAdapter(gateway);

        var result = await adapter.RunAsync(new SandboxCommand(["git", "status"]), CancellationToken.None);

        result.ExitCode.Should().Be(3);
        result.Succeeded.Should().BeFalse();
        result.Stdout.Should().Be("on stdout\n");
        // Unlike the old sentinel runner (which could never separate stderr and always returned it empty),
        // the SDK captures a genuine stderr and the adapter surfaces it.
        result.Stderr.Should().Be("on stderr\n");
    }

    [Fact]
    public async Task RunAsync_passes_an_absolute_working_directory_and_maps_the_result()
    {
        var gateway = new ScriptedSandboxGateway { CommandExitCode = 0, CommandStdout = "ok" };
        await using var adapter = CreateAdapter(gateway);

        // A /workspace-rooted working directory is accepted (stripped to the SDK's workspace-relative form).
        var result = await adapter.RunAsync(
            new SandboxCommand(["git", "rev-parse", "HEAD"], "/workspace/target"),
            CancellationToken.None
        );

        result.Succeeded.Should().BeTrue();
        result.Stdout.Should().Be("ok");
    }

    [Fact]
    public async Task RunAsync_forwards_the_commands_environment_to_the_gateway_as_the_env_overlay()
    {
        var gateway = new ScriptedSandboxGateway { CommandExitCode = 0 };
        await using var adapter = CreateAdapter(gateway);

        var result = await adapter.RunAsync(
            new SandboxCommand(
                ["git", "rev-parse", "--show-toplevel"],
                "/workspace/review_repo",
                new Dictionary<string, string> { ["GIT_CONFIG_COUNT"] = "1", ["PYTHONDONTWRITEBYTECODE"] = "1" }
            ),
            CancellationToken.None
        );

        result.Succeeded.Should().BeTrue();
        using var body = JsonDocument.Parse(gateway.LastSubmitBody!);
        var env = body.RootElement.GetProperty("env");
        env.GetProperty("GIT_CONFIG_COUNT").GetString().Should().Be("1");
        env.GetProperty("PYTHONDONTWRITEBYTECODE").GetString().Should().Be("1");
        env.EnumerateObject().Should().HaveCount(2);
        body.RootElement.GetProperty("cwd").GetProperty("path").GetString().Should().Be("review_repo");
    }

    [Fact]
    public async Task RunAsync_without_an_environment_sends_no_env_field()
    {
        var gateway = new ScriptedSandboxGateway { CommandExitCode = 0 };
        await using var adapter = CreateAdapter(gateway);

        _ = await adapter.RunAsync(new SandboxCommand(["git", "status"]), CancellationToken.None);

        using var body = JsonDocument.Parse(gateway.LastSubmitBody!);
        body.RootElement.TryGetProperty("env", out _).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_sends_a_per_command_timeout_as_that_operations_gateway_execution_timeout()
    {
        var gateway = new ScriptedSandboxGateway { CommandExitCode = 0 };
        await using var adapter = CreateAdapter(
            gateway,
            new SandboxLimits { CommandTimeout = TimeSpan.FromMinutes(5) }
        );

        _ = await adapter.RunAsync(
            new SandboxCommand(["python3", "setup.py"], Timeout: TimeSpan.FromMinutes(11)),
            CancellationToken.None
        );

        using var body = JsonDocument.Parse(gateway.LastSubmitBody!);
        body.RootElement.GetProperty("timeout_secs").GetInt64().Should().Be(660);
    }

    [Fact]
    public async Task RunAsync_without_a_timeout_sends_the_configured_command_timeout()
    {
        var gateway = new ScriptedSandboxGateway { CommandExitCode = 0 };
        await using var adapter = CreateAdapter(
            gateway,
            new SandboxLimits { CommandTimeout = TimeSpan.FromMinutes(7) }
        );

        _ = await adapter.RunAsync(new SandboxCommand(["git", "status"]), CancellationToken.None);

        using var body = JsonDocument.Parse(gateway.LastSubmitBody!);
        body.RootElement.GetProperty("timeout_secs").GetInt64().Should().Be(420);
    }

    [Fact]
    public async Task RunAsync_cancels_client_side_at_the_per_command_timeout_not_the_configured_one()
    {
        // Command-submit entry proves the deadline is armed. No operation response is returned, so the
        // SDK's separate poll deadline cannot satisfy the assertion. Setup consumes no fake time.
        var clock = new FakeTimeProvider();
        using var gateway = new CancellationObservingTransport(token =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(99));
            token.IsCancellationRequested.Should().BeFalse("the command still has one millisecond left");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            token.IsCancellationRequested.Should().BeTrue("the command's 100 ms deadline must reach the HTTP request");
        });
        await using var adapter = CreateAdapter(
            gateway,
            new SandboxLimits { CommandTimeout = TimeSpan.FromMinutes(5) },
            clock
        );

        var act = () =>
            adapter.RunAsync(
                new SandboxCommand(["sleep", "600"], Timeout: TimeSpan.FromMilliseconds(100)),
                CancellationToken.None
            );

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("00:00:00.1000000");
        gateway.RequestObserved.Should().BeTrue("the request must reach the transport before cancellation");
    }

    [Fact]
    public async Task RunAsync_preserves_caller_cancellation_when_the_command_deadline_also_expires()
    {
        var clock = new FakeTimeProvider();
        using var caller = new CancellationTokenSource();
        using var gateway = new CancellationObservingTransport(token =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(99));
            token.IsCancellationRequested.Should().BeFalse();
            caller.Cancel();
            token.IsCancellationRequested.Should().BeTrue("caller cancellation must reach the active HTTP request");
            clock.Advance(TimeSpan.FromMilliseconds(1));
        });
        await using var adapter = CreateAdapter(
            gateway,
            new SandboxLimits { CommandTimeout = TimeSpan.FromMinutes(5) },
            clock
        );

        var act = () =>
            adapter.RunAsync(
                new SandboxCommand(["sleep", "600"], Timeout: TimeSpan.FromMilliseconds(100)),
                caller.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        gateway.RequestObserved.Should().BeTrue();
    }

    [Fact]
    public async Task RunAsync_caps_output_at_the_configured_limit()
    {
        var stdout = new string('x', 5000);
        var gateway = new ScriptedSandboxGateway { CommandExitCode = 0, CommandStdout = stdout };
        var limits = new SandboxLimits { MaxOutputChars = 1000 };
        await using var adapter = CreateAdapter(gateway, limits);

        var result = await adapter.RunAsync(new SandboxCommand(["cat", "big.txt"]), CancellationToken.None);

        result.Stdout.Should().Be(new string('x', 1000) + SandboxLimits.TruncationMarker);
    }

    [Fact]
    public async Task Operator_receipt_adapter_preserves_multi_megabyte_stdout_without_changing_default_cap()
    {
        var receipt = "{\"schema\":1,\"inventory\":\"" + new string('x', 2_184_989) + "\"}";
        var gateway = new ScriptedSandboxGateway { CommandStdout = receipt };
        await using var operatorAdapter = CreateAdapter(
            gateway,
            new SandboxLimits { MaxOutputChars = 32 * 1024 * 1024 }
        );
        var result = await operatorAdapter.RunAsync(
            new SandboxCommand(["python3", "-c", "print(receipt)"]),
            CancellationToken.None
        );
        result.Stdout.Should().Be(receipt);
        result.Stdout.Should().NotContain(SandboxLimits.TruncationMarker);
        new SandboxLimits().CapOutput(receipt).Should().Contain(SandboxLimits.TruncationMarker);
    }

    [Fact]
    public async Task RunAsync_maps_a_gateway_execution_timeout_to_TimeoutException()
    {
        var gateway = new ScriptedSandboxGateway { SimulateExecutionTimeout = true };
        await using var adapter = CreateAdapter(gateway);

        var act = () => adapter.RunAsync(new SandboxCommand(["sleep", "600"]), CancellationToken.None);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("timeout");
    }

    [Fact]
    public async Task RunAsync_logs_a_terminal_outcome_when_the_gateway_times_out()
    {
        var gateway = new ScriptedSandboxGateway { SimulateExecutionTimeout = true };
        var logger = new CapturingLogger<SandboxSessionAdapter>();
        await using var adapter = CreateAdapter(gateway, logger: logger);

        var act = () =>
            adapter.RunAsync(new SandboxCommand(["sleep", "600"], "/workspace/reviewbot"), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        logger.CountAtLevel(LogLevel.Information, "Daemon sandbox command starting").Should().Be(1);
        logger
            .MessagesAtLevel(LogLevel.Warning)
            .Should()
            .ContainSingle(message =>
                message.Contains("Daemon sandbox command failed", StringComparison.Ordinal)
                && message.Contains("sess-1", StringComparison.Ordinal)
                && message.Contains("reviewbot", StringComparison.Ordinal)
                && message.Contains("sleep 600", StringComparison.Ordinal)
                && message.Contains("timed out", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task ReadFileAsync_returns_the_exact_file_content()
    {
        var gateway = new ScriptedSandboxGateway { ReadBytes = Encoding.UTF8.GetBytes("knowledge\n") };
        await using var adapter = CreateAdapter(gateway);

        var read = await adapter.ReadFileAsync("/workspace/reviewbot/_toc.md", 1024, CancellationToken.None);

        read.Content.Should().Be("knowledge\n");
        read.TooLarge.Should().BeFalse();
    }

    [Fact]
    public async Task ReadFileAsync_reads_an_empty_file_as_empty_string()
    {
        var gateway = new ScriptedSandboxGateway { ReadBytes = [] };
        await using var adapter = CreateAdapter(gateway);

        var read = await adapter.ReadFileAsync("/workspace/reviewbot/empty.md", 1024, CancellationToken.None);

        read.Content.Should().Be(string.Empty);
    }

    [Fact]
    public async Task ReadFileAsync_returns_missing_when_the_file_is_missing()
    {
        var gateway = new ScriptedSandboxGateway { ReadMissing = true };
        await using var adapter = CreateAdapter(gateway);

        var read = await adapter.ReadFileAsync("/workspace/reviewbot/absent.md", 1024, CancellationToken.None);

        read.Should().Be(SandboxFileRead.Missing);
        read.Exists.Should().BeFalse();
    }

    [Fact]
    public async Task ReadFileAsync_refuses_a_file_larger_than_the_callers_ceiling()
    {
        // The SDK's own cap raises SandboxException(Protocol, IsDirectReadCapExceeded); the adapter maps it
        // to a VALUE. Left as an exception it would be swallowed by the knowledge readers' catch-all and
        // arrive as "no prior knowledge" — an over-size Knowledge Base is the one thing that must not look
        // like an empty one. This is the sandbox half of the guarantee HostFileSystem makes host-side.
        var gateway = new ScriptedSandboxGateway { ReadBytes = Encoding.UTF8.GetBytes(new string('x', 4096)) };
        await using var adapter = CreateAdapter(gateway);

        var read = await adapter.ReadFileAsync("/workspace/reviewbot/_index.jsonl", 1024, CancellationToken.None);

        read.Should().Be(SandboxFileRead.Refused);
        read.Content.Should().BeNull();
        read.Exists.Should().BeTrue();
    }

    [Fact]
    public async Task ReadFileAsync_reads_a_file_exactly_at_the_ceiling()
    {
        // Inclusive, matching HostFileSystem. The two routes read the same store in pooled and non-pooled
        // mode, so a boundary that disagrees means the same file is knowledge on one and silence on the other.
        var gateway = new ScriptedSandboxGateway { ReadBytes = Encoding.UTF8.GetBytes(new string('x', 1024)) };
        await using var adapter = CreateAdapter(gateway);

        var read = await adapter.ReadFileAsync("/workspace/reviewbot/_index.jsonl", 1024, CancellationToken.None);

        read.Content.Should().HaveLength(1024);
    }

    [Fact]
    public async Task ReadFileAsync_rethrows_when_the_session_is_evicted()
    {
        // An evicted session collapses to SandboxErrorKind.NotFound just like a missing path, but its
        // error_code is session_not_found — the adapter must surface it as an error, NOT silently degrade
        // it to a missing file. Only a genuinely missing PATH degrades.
        var gateway = new ScriptedSandboxGateway { SessionEvicted = true };
        await using var adapter = CreateAdapter(gateway);

        var act = () => adapter.ReadFileAsync("/workspace/reviewbot/_toc.md", 1024, CancellationToken.None);

        var exception = await act.Should().ThrowAsync<AchieveAi.LmDotnetTools.Sandbox.SandboxException>();
        exception.Which.ErrorCode.Should().Be("session_not_found");
    }

    [Fact]
    public async Task ReadFileAsync_rethrows_on_a_bare_404_without_error_code()
    {
        // A code-less 404 is AMBIGUOUS — the direct API also 404s an evicted session — so it is NOT a
        // definitive missing path. The adapter must surface it as a real error, not degrade to missing.
        var gateway = new ScriptedSandboxGateway { BareNotFound = true };
        await using var adapter = CreateAdapter(gateway);

        var act = () => adapter.ReadFileAsync("/workspace/reviewbot/legacy.md", 1024, CancellationToken.None);

        var exception = await act.Should().ThrowAsync<AchieveAi.LmDotnetTools.Sandbox.SandboxException>();
        exception.Which.Kind.Should().Be(AchieveAi.LmDotnetTools.Sandbox.SandboxErrorKind.NotFound);
        exception.Which.ErrorCode.Should().BeNull();
    }

    [Fact]
    public async Task ListFilesAsync_returns_entry_names_including_dotfiles_and_embedded_spaces()
    {
        var entries = new[] { "_toc.md", ".gitkeep", "null checks.md" };
        var gateway = new ScriptedSandboxGateway { ReadBytes = Encoding.UTF8.GetBytes(string.Join('\0', entries)) };
        await using var adapter = CreateAdapter(gateway);

        var names = await adapter.ListFilesAsync("/workspace/reviewbot/KnowledgeBase", CancellationToken.None);

        names.Should().Equal("_toc.md", ".gitkeep", "null checks.md");
    }

    [Fact]
    public async Task ListFilesAsync_returns_empty_when_the_directory_is_missing()
    {
        var gateway = new ScriptedSandboxGateway { ListMissing = true };
        await using var adapter = CreateAdapter(gateway);

        var names = await adapter.ListFilesAsync("/workspace/reviewbot/absent", CancellationToken.None);

        names.Should().BeEmpty();
    }

    [Fact]
    public async Task ListFilesAsync_rethrows_when_the_session_is_evicted()
    {
        // As with a read, an evicted session must surface as an error rather than a fake empty listing:
        // only a genuinely missing directory (path_not_found) degrades to empty.
        var gateway = new ScriptedSandboxGateway { SessionEvicted = true };
        await using var adapter = CreateAdapter(gateway);

        var act = () => adapter.ListFilesAsync("/workspace/reviewbot/KnowledgeBase", CancellationToken.None);

        var exception = await act.Should().ThrowAsync<AchieveAi.LmDotnetTools.Sandbox.SandboxException>();
        exception.Which.ErrorCode.Should().Be("session_not_found");
    }

    [Fact]
    public async Task ListFilesAsync_rethrows_on_a_bare_404_without_error_code()
    {
        // A code-less 404 is ambiguous (the direct API also 404s an evicted session), so it is NOT a
        // definitive missing path; the adapter must surface it as an error rather than a fake empty listing.
        var gateway = new ScriptedSandboxGateway { BareNotFound = true };
        await using var adapter = CreateAdapter(gateway);

        var act = () => adapter.ListFilesAsync("/workspace/reviewbot/legacy", CancellationToken.None);

        var exception = await act.Should().ThrowAsync<AchieveAi.LmDotnetTools.Sandbox.SandboxException>();
        exception.Which.Kind.Should().Be(AchieveAi.LmDotnetTools.Sandbox.SandboxErrorKind.NotFound);
        exception.Which.ErrorCode.Should().BeNull();
    }

    [Fact]
    public async Task WriteFileAsync_completes_when_the_write_finalizes()
    {
        var gateway = new ScriptedSandboxGateway();
        await using var adapter = CreateAdapter(gateway);

        var act = () =>
            adapter.WriteFileAsync("/workspace/reviewbot/README.md", "hello\nworld\n", CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task WriteFileAsync_maps_a_write_failure_to_IOException()
    {
        var gateway = new ScriptedSandboxGateway { WriteFailsIntegrity = true };
        await using var adapter = CreateAdapter(gateway);

        var act = () => adapter.WriteFileAsync("/workspace/reviewbot/README.md", "content", CancellationToken.None);

        (await act.Should().ThrowAsync<IOException>()).Which.Message.Should().Contain("/workspace/reviewbot/README.md");
    }

    private sealed class CancellationObservingTransport(Action<CancellationToken> observe)
        : DelegatingHandler(new ScriptedSandboxGateway())
    {
        internal bool RequestObserved { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            // Mount discovery is shared by the SDK and deliberately uses its own cancellation budget.
            if (
                request.Method != HttpMethod.Post
                || !request.RequestUri!.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal)
            )
            {
                return base.SendAsync(request, cancellationToken);
            }

            RequestObserved = true;
            observe(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The command must cancel before a gateway response is returned.");
        }
    }
}
