using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Xunit;

namespace AchieveAi.LmDotnetTools.Sandbox.Tests;

/// <summary>
/// The shared prepare/status route (LmDotnetTools #1005): an accepted preparation keeps its operation id on every
/// failure, <see cref="SandboxClient.ResumeSourcePreparationAsync"/> waits on a saved id without preparing again, and
/// both public preparation paths map the gateway's codes the same way. Timers run on <see cref="ScriptedClock"/>, so
/// nothing waits in real time.
/// </summary>
public sealed class SandboxClientSourcePreparationPollTests
{
    private const string Path = "/api/v1/apps/self/plugins/prepare";
    private const string OperationId = "2276472b-0b6e-4db9-8c50-0cb8c93b07aa";
    private const string RestoredOperationId = "6a0d1d55-5c3d-4f0e-9a43-7d1a2bb0c001";
    private const string Preparing = $$"""{"status":"preparing","operationId":"{{OperationId}}"}""";

    private const string Ready = """
        {"status":"ready","sourceVersion":"v-123","sourceMode":"exact",
         "sourceReceipt":{"sources":[{"kind":"marketplace","marketplace":"team","plugin":null,
           "url":"https://github.com/acme/plugins.git","repo_key":"plugins-0a1b",
           "sha":"8ca22dba9a94f28898bbce59f2537ff4d87c747d","subdir":null}],"exactRepeatSupported":true},
         "recipe":{"effective":[{"marketplace":"team","plugin":"chosen"}]}}
        """;

    private static readonly TimeSpan S_transportTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "preparation_not_found", SandboxErrorKind.NotFound)]
    [InlineData(HttpStatusCode.Gone, "source_snapshot_expired", SandboxErrorKind.Conflict)]
    [InlineData(HttpStatusCode.Forbidden, "marketplace_access_denied", SandboxErrorKind.Authorization)]
    [InlineData(HttpStatusCode.TooManyRequests, "preparation_capacity", SandboxErrorKind.Unavailable)]
    public async Task PrepareSourcesAsync_AcceptedThenErrorStatus_KeepsOperationIdAndCode(
        HttpStatusCode status,
        string code,
        SandboxErrorKind kind
    )
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            $$"""{"error":"token=SECRET","code":{{(int)status}},"error_code":"{{code}}"}""",
            status
        );

        var thrown = await PrepareAndCatchAsync(client);

        thrown.Kind.Should().Be(kind);
        thrown.StatusCode.Should().Be((int)status);
        thrown.ErrorCode.Should().Be(code);
        thrown.OperationId.Should().Be(OperationId);
        thrown.Message.Should().NotContain("SECRET");
        handler.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post, HttpMethod.Get);
    }

    [Fact]
    public async Task PrepareSourcesAsync_AcceptedThenUnavailable_KeepsRetryMetadataAndOperationId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.On(
            request => request.Method == HttpMethod.Get,
            _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent(
                        """{"error":"x","code":503,"error_code":"marketplace_broker_unavailable","retryable":true}""",
                        Encoding.UTF8,
                        "application/json"
                    ),
                };
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                return response;
            }
        );

        var thrown = await PrepareAndCatchAsync(client);

        thrown.Kind.Should().Be(SandboxErrorKind.Unavailable);
        thrown.StatusCode.Should().Be(503);
        thrown.ErrorCode.Should().Be("marketplace_broker_unavailable");
        thrown.Retryable.Should().BeTrue();
        thrown.RetryAfter.Should().Be(TimeSpan.FromSeconds(7));
        thrown.OperationId.Should().Be(OperationId);
        handler.Requests.Should().HaveCount(2, "the SDK never retries a preparation on its own");
    }

    [Fact]
    public async Task PrepareSourcesAsync_AcceptedThenNetworkFailure_KeepsOperationId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.On(request => request.Method == HttpMethod.Get, _ => throw new HttpRequestException("refused"));

        var thrown = await PrepareAndCatchAsync(client);

        thrown.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        thrown.Message.Should().StartWith("Could not reach the sandbox gateway");
        thrown.OperationId.Should().Be(OperationId);
        thrown.StatusCode.Should().BeNull();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"status":"preparing","operationId":"not-a-guid"}""")]
    [InlineData("""{"status":"done"}""")]
    [InlineData("""{"status":"\uD800"}""")]
    [InlineData("""{"status":"preparing","operationId":"\uD800"}""")]
    [InlineData($$"""{"status":"preparing","operationId":"{{RestoredOperationId}}","operationId":"{{OperationId}}"}""")]
    // An escaped lone surrogate in a property name: each row trips a different name lookup (status, the receipt, its
    // sources) before any value is checked.
    [InlineData($$"""{"status":"preparing","operationId":"{{RestoredOperationId}}","\uD800\uD800":1}""")]
    [InlineData("""{"sourceReceipt":{"sources":[]},"\uD800\uD800\uD800":1,"sourceVersion":"v-1","status":"ready"}""")]
    [InlineData("""{"status":"ready","sourceVersion":"v-1","sourceReceipt":{"sources":[],"\uD800\uD800":1}}""")]
    public async Task PrepareSourcesAsync_AcceptedThenMalformedPoll_IsProtocolWithOperationId(string body)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(HttpMethod.Get, $"{Path}/{OperationId}", body);
        using var outstanding = new CancellationTokenSource();

        var thrown = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on its malformed poll reply", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.StatusCode.Should().Be(200);
        thrown.OperationId.Should().Be(OperationId);
        handler.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post, HttpMethod.Get);
    }

    [Fact]
    public async Task PrepareSourcesAsync_FailureAfterARestoredId_CarriesTheRestoredId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            $$"""{"status":"preparing","operationId":"{{RestoredOperationId}}"}"""
        );
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{RestoredOperationId}",
            """{"status":"failed","error_code":"preparation_expired"}"""
        );

        var thrown = await PrepareAndCatchAsync(client);

        thrown.Kind.Should().Be(SandboxErrorKind.Conflict);
        thrown.ErrorCode.Should().Be("preparation_expired");
        thrown.OperationId.Should().Be(RestoredOperationId);
        handler.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task PrepareSourcesAsync_PollTransportTimeout_KeepsOperationId()
    {
        var clock = new ScriptedClock();
        var (client, handler) = TestSupport.CreateBorrowedClient(transportTimeout: S_transportTimeout, clock: clock);
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        var polled = HangOnGet(handler);
        using var outstanding = new CancellationTokenSource();

        var call = PrepareAndCatchAsync(client, outstanding.Token);
        await polled.Task.WithinAsync("the first poll reaching the gateway", outstanding);
        clock.Fire(S_transportTimeout).Should().Be(1, "only the hanging poll's transport budget is live");
        var thrown = await call.WithinAsync("the prepare failing on the poll's transport timeout", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        thrown.Message.Should().Contain("transport timeout");
        thrown.OperationId.Should().Be(OperationId);
    }

    [Fact]
    public async Task PrepareSourcesAsync_MaxWaitElapses_IsTransportTimeoutWithOperationId()
    {
        var clock = new ScriptedClock();
        var (client, handler) = TestSupport.CreateBorrowedClient(transportTimeout: S_transportTimeout, clock: clock);
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        var polled = HangOnGet(handler);
        var maxWait = TimeSpan.FromMinutes(1);
        using var outstanding = new CancellationTokenSource();

        var call = Record.ExceptionAsync(() =>
            client.PrepareSourcesAsync(
                new SandboxSourcePreparationRequest(["team"]) { MaxWait = maxWait },
                outstanding.Token
            )
        );
        await polled.Task.WithinAsync("the first poll reaching the gateway", outstanding);
        clock.Fire(maxWait).Should().Be(1);
        var thrown = (await call.WithinAsync("the prepare failing at its maxWait", outstanding))
            .Should()
            .BeOfType<SandboxException>()
            .Subject;

        thrown.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        thrown.Message.Should().Be($"Sandbox gateway did not finish preparing sandbox sources within {maxWait}.");
        thrown.OperationId.Should().Be(OperationId);
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_StartsWithAnAppBoundGetAndSendsNoPost()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Get, $"{Path}/{OperationId}", Ready);

        var prepared = await client.ResumeSourcePreparationAsync(OperationId);

        prepared.Status.Should().Be(SandboxSourcePreparationStatus.Ready);
        prepared.SourceVersion.Should().Be("v-123");
        prepared.OperationId.Should().Be(OperationId);
        var sent = handler.Requests.Single();
        sent.Method.Should().Be(HttpMethod.Get);
        sent.Uri.Host.Should().Be("127.0.0.1", "the configured gateway, never a Location header");
        sent.Uri.PathAndQuery.Should().Be($"{Path}/{OperationId}?app_id=app-1");
        sent.SbxAppId.Should().Be("app-1");
        sent.SbxAppKey.Should().Be(TestSupport.ValidSecret);
        sent.Body.Should().BeNull();
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_PollsUntilReadyAndFollowsARestoredId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            $$"""{"status":"preparing","operationId":"{{RestoredOperationId}}"}"""
        );
        handler.OnJson(HttpMethod.Get, $"{Path}/{RestoredOperationId}", Ready);

        var prepared = await client.ResumeSourcePreparationAsync(OperationId, TimeSpan.FromMinutes(1));

        prepared.Status.Should().Be(SandboxSourcePreparationStatus.Ready);
        prepared.OperationId.Should().Be(RestoredOperationId);
        handler
            .Requests.Select(request => (request.Method, request.Uri.AbsolutePath))
            .Should()
            .Equal((HttpMethod.Get, $"{Path}/{OperationId}"), (HttpMethod.Get, $"{Path}/{RestoredOperationId}"));
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_UnknownOrForeignOperation_IsNotFoundWithOperationId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            """{"error":"x","code":404,"error_code":"preparation_not_found"}""",
            HttpStatusCode.NotFound
        );

        var thrown = await ResumeAndCatchAsync(client);

        thrown.Kind.Should().Be(SandboxErrorKind.NotFound);
        thrown.ErrorCode.Should().Be("preparation_not_found");
        thrown.OperationId.Should().Be(OperationId);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_ExpiredPreparation_IsConflictWithOperationId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            """{"status":"failed","error_code":"preparation_expired"}"""
        );

        var thrown = await ResumeAndCatchAsync(client);

        thrown.Kind.Should().Be(SandboxErrorKind.Conflict);
        thrown.ErrorCode.Should().Be("preparation_expired");
        thrown.StatusCode.Should().Be(200);
        thrown.OperationId.Should().Be(OperationId);
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_PreCancelled_SendsNothing()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var act = () => client.ResumeSourcePreparationAsync(OperationId, ct: cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_CancelledMidPoll_PropagatesCancellation()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        var polled = HangOnGet(handler);
        using var cts = new CancellationTokenSource();

        var call = client.ResumeSourcePreparationAsync(OperationId, ct: cts.Token);
        await polled.Task.WithinAsync("the resume's poll reaching the gateway", cts);
        await cts.CancelAsync();

        var thrown = await Record.ExceptionAsync(() => call).WithinAsync("the cancelled resume ending", cts);
        thrown.Should().BeAssignableTo<OperationCanceledException>("caller cancellation is never a SandboxException");
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("2276472b0b6e4db98c500cb8c93b07aa")]
    [InlineData("{2276472b-0b6e-4db9-8c50-0cb8c93b07aa}")]
    [InlineData(" 2276472b-0b6e-4db9-8c50-0cb8c93b07aa")]
    [InlineData("2276472b-0b6e-4db9-8c50-0cb8c93b07aa/../x")]
    public async Task ResumeSourcePreparationAsync_InvalidOperationId_ThrowsWithoutSending(string operationId)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());

        var act = () => client.ResumeSourcePreparationAsync(operationId);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("operationId");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_NullOperationId_ThrowsWithoutSending()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());

        var act = () => client.ResumeSourcePreparationAsync(null!);

        (await act.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be("operationId");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ResumeSourcePreparationAsync_NonPositiveMaxWait_ThrowsWithoutSending(int seconds)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());

        var act = () => client.ResumeSourcePreparationAsync(OperationId, TimeSpan.FromSeconds(seconds));

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("maxWait");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothPreparationPaths_FailedAccessDenied_IsAuthorizationWithCode(bool sourcesPath)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, """{"status":"failed","error_code":"marketplace_access_denied"}""");

        var thrown = await CatchAsync(sourcesPath ? PrepareSources(client) : PrepareSelection(client));

        thrown.Kind.Should().Be(SandboxErrorKind.Authorization);
        thrown.ErrorCode.Should().Be("marketplace_access_denied");
        thrown.StatusCode.Should().Be(200);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothPreparationPaths_ForbiddenAccessDenied_IsAuthorizationWithCode(bool sourcesPath)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(
            HttpMethod.Post,
            Path,
            """{"error":"x","code":403,"error_code":"marketplace_access_denied"}""",
            HttpStatusCode.Forbidden
        );

        var thrown = await CatchAsync(sourcesPath ? PrepareSources(client) : PrepareSelection(client));

        thrown.Kind.Should().Be(SandboxErrorKind.Authorization);
        thrown.ErrorCode.Should().Be("marketplace_access_denied");
        thrown.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task PrepareMarketplacePluginSelectionAsync_AcceptedThenFailed_KeepsOperationIdAndKind()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            """{"status":"failed","error_code":"preparation_expired"}"""
        );

        var thrown = await CatchAsync(PrepareSelection(client));

        thrown.Kind.Should().Be(SandboxErrorKind.Conflict);
        thrown.ErrorCode.Should().Be("preparation_expired");
        thrown.OperationId.Should().Be(OperationId);
    }

    [Fact]
    public async Task PrepareSourcesAsync_AcceptedThenBrokenPollBody_IsTransportFailureWithOperationId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.On(request => request.Method == HttpMethod.Get, _ => BrokenOkBody());

        var thrown = await PrepareAndCatchAsync(client);

        thrown.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        thrown.StatusCode.Should().BeNull();
        thrown.OperationId.Should().Be(OperationId);
        InnerChain(thrown).Should().ContainItemsAssignableTo<IOException>("the broken read stays the root cause");
        thrown.Message.Should().NotContain("SECRET");
        thrown
            .Message.Should()
            .Be(
                $"The connection to the sandbox gateway failed during 'api/v1/apps/self/plugins/prepare/{OperationId}?app_id=app-1'.",
                "the configured server address is left out of the message"
            );
        handler.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post, HttpMethod.Get);
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_BrokenBodyAfterARestoredId_CarriesTheRestoredId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            $$"""{"status":"preparing","operationId":"{{RestoredOperationId}}"}"""
        );
        handler.On(request => request.RequestUri!.AbsolutePath == $"{Path}/{RestoredOperationId}", _ => BrokenOkBody());

        var thrown = await ResumeAndCatchAsync(client);

        thrown.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        thrown.OperationId.Should().Be(RestoredOperationId);
        handler.Requests.Should().OnlyContain(request => request.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task ResumeSourcePreparationAsync_TwoFailedWaits_KeepTheSavedIdAndNeverPostAgain()
    {
        // Prepare fails on a broken poll body, the first resume on its maxWait, and the second resume finishes: each
        // failure hands back the id the next resume needs, and only the first call ever POSTs.
        var clock = new ScriptedClock();
        var (client, handler) = TestSupport.CreateBorrowedClient(transportTimeout: S_transportTimeout, clock: clock);
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        var gets = 0;
        var secondGet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.OnHang(request =>
        {
            if (request.Method != HttpMethod.Get || ++gets != 2)
            {
                return false;
            }

            secondGet.TrySetResult();
            return true;
        });
        handler.On(
            request => request.Method == HttpMethod.Get,
            _ =>
                gets == 1
                    ? BrokenOkBody()
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(Ready, Encoding.UTF8, "application/json"),
                    }
        );
        var maxWait = TimeSpan.FromMinutes(1);
        using var outstanding = new CancellationTokenSource();

        var first = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on its broken poll body", outstanding);
        var resumed = CatchAsync(() =>
            client.ResumeSourcePreparationAsync(first.OperationId!, maxWait, outstanding.Token)
        );
        await secondGet.Task.WithinAsync("the first resume's GET reaching the gateway", outstanding);
        clock.Fire(maxWait).Should().Be(1, "only the resume's maxWait is due");
        var second = await resumed.WithinAsync("the first resume failing at its maxWait", outstanding);
        var prepared = await client
            .ResumeSourcePreparationAsync(second.OperationId!, maxWait, outstanding.Token)
            .WithinAsync("the second resume finishing", outstanding);

        first.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        first.OperationId.Should().Be(OperationId);
        second.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        second.Message.Should().Contain($"within {maxWait}");
        second.OperationId.Should().Be(OperationId);
        prepared.Status.Should().Be(SandboxSourcePreparationStatus.Ready);
        prepared.OperationId.Should().Be(OperationId);
        handler
            .Requests.Select(request => (request.Method, request.Uri.AbsolutePath))
            .Should()
            .Equal(
                (HttpMethod.Post, Path),
                (HttpMethod.Get, $"{Path}/{OperationId}"),
                (HttpMethod.Get, $"{Path}/{OperationId}"),
                (HttpMethod.Get, $"{Path}/{OperationId}")
            );
    }

    [Theory]
    [InlineData("""{"status":"ready","sourceReceipt":{"recipe":{"effective":null}}}""")]
    [InlineData("""{"status":"ready","sourceReceipt":{"recipe":{"effective":[{"marketplace":"team"}]}}}""")]
    [InlineData(
        """{"status":"ready","sourceReceipt":{"recipe":{"effective":[{"marketplace":"team","plugin":"other"}]}}}"""
    )]
    [InlineData(
        """{"status":"ready","sourceReceipt":{"recipe":{"effective":[{"marketplace":"team","plugin":"chosen"},{"marketplace":"team","plugin":"chosen"}]}}}"""
    )]
    [InlineData("""{"status":"ready","sourceReceipt":"x"}""")]
    public async Task PrepareMarketplacePluginSelectionAsync_InvalidReplyAfterARestoredId_CarriesTheRestoredId(
        string reply
    )
    {
        var (client, handler) = RestoredThen(reply);

        var thrown = await CatchAsync(PrepareSelection(client));

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.StatusCode.Should().Be(200);
        thrown.OperationId.Should().Be(RestoredOperationId);
        handler.Requests.Should().HaveCount(3);
    }

    private const string ArchiveDigest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ArchiveContentDigest = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ArchiveRow = $$"""
        {"kind":"archive","app_id":"app-1","alias":"team","url":"https://publisher.example/releases/package",
         "sha256":"{{ArchiveDigest}}","content_sha256":"{{ArchiveContentDigest}}","plugin":"chosen"}
        """;
    private const string ArchiveEffective = """
        "sourceReceipt":{"recipe":{"effective":[{"marketplace":"team","plugin":"chosen"}]}}
        """;

    [Theory]
    [InlineData($$"""{"status":"ready","sourceVersion":"v-1",{{ArchiveEffective}}}""")]
    [InlineData($$"""{"status":"ready","resolvedArchiveReceipts":[{{ArchiveRow}}],{{ArchiveEffective}}}""")]
    [InlineData($$"""{"status":"unversioned","resolvedArchiveReceipts":[{{ArchiveRow}}],{{ArchiveEffective}}}""")]
    [InlineData($$"""{"status":"ready","sourceVersion":"v-1","resolvedArchiveReceipts":"x",{{ArchiveEffective}}}""")]
    [InlineData(
        $$$$"""{"status":"ready","sourceVersion":"v-1","resolvedArchiveReceipts":[{{{{ArchiveRow}}}}],"sourceReceipt":{"recipe":{"effective":[]}}}"""
    )]
    public async Task PrepareMarketplaceArchiveSelectionAsync_InvalidReplyAfterARestoredId_CarriesTheRestoredId(
        string reply
    )
    {
        var (client, handler) = RestoredThen(reply);
        var archive = new SandboxAppMarketplaceArchive(
            "app-1",
            "team",
            "https://publisher.example/releases/package",
            ArchiveDigest,
            ArchiveContentDigest,
            "chosen"
        );

        var thrown = await CatchAsync(() =>
            client.PrepareMarketplaceArchiveSelectionAsync(["team"], [new("team", "chosen")], [archive])
        );

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.OperationId.Should().Be(RestoredOperationId);
        handler.Requests.Should().HaveCount(3);
    }

    [Theory]
    [InlineData($$"""{"status":42,"operationId":"{{OperationId}}"}""")]
    [InlineData($$"""{"operationId":"{{OperationId}}"}""")]
    [InlineData($$"""{"status":"done","operationId":"{{OperationId}}"}""")]
    [InlineData($$"""{"status":"\uD800","operationId":"{{OperationId}}"}""")]
    [InlineData($$"""{"status":"preparing","operationId":"{{OperationId}}","\uD800\uD800":1}""")]
    public async Task PrepareSourcesAsync_AcceptedReplyWithInvalidStatus_KeepsItsOperationIdForResume(string accepted)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, accepted, HttpStatusCode.Accepted);
        handler.OnJson(HttpMethod.Get, $"{Path}/{OperationId}", Ready);
        using var outstanding = new CancellationTokenSource();

        var thrown = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on its malformed accepted reply", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.StatusCode.Should().Be(202);
        thrown.OperationId.Should().Be(OperationId);
        var resumed = await client
            .ResumeSourcePreparationAsync(thrown.OperationId!, ct: outstanding.Token)
            .WithinAsync("the resume of the accepted id finishing", outstanding);
        resumed.Status.Should().Be(SandboxSourcePreparationStatus.Ready);
        handler
            .Requests.Select(request => (request.Method, request.Uri.AbsolutePath))
            .Should()
            .Equal((HttpMethod.Post, Path), (HttpMethod.Get, $"{Path}/{OperationId}"));
    }

    [Theory]
    [InlineData("""{"status":42,"operationId":"not-a-guid"}""", HttpStatusCode.Accepted)]
    [InlineData("""{"status":42,"operationId":42}""", HttpStatusCode.Accepted)]
    [InlineData("""{"status":"done","operationId":"00000000-0000-0000-0000-000000000000"}""", HttpStatusCode.Accepted)]
    [InlineData($$"""{"operationId":" {{OperationId}}"}""", HttpStatusCode.Accepted)]
    [InlineData($$"""{"status":"done","operationId":"{{{OperationId}}}"}""", HttpStatusCode.Accepted)]
    [InlineData($$"""[{"operationId":"{{OperationId}}"}]""", HttpStatusCode.Accepted)]
    [InlineData(Preparing, HttpStatusCode.OK)]
    [InlineData("""{"status":"preparing","operationId":null}""", HttpStatusCode.Accepted)]
    [InlineData("""{"status":"preparing","operationId":""}""", HttpStatusCode.Accepted)]
    [InlineData("""{"status":"preparing","operationId":"\uD800"}""", HttpStatusCode.Accepted)]
    [InlineData(
        $$"""{"status":"preparing","operationId":"{{OperationId}}","operationId":"{{RestoredOperationId}}"}""",
        HttpStatusCode.Accepted
    )]
    [InlineData(
        $$"""{"status":"preparing","operationId":"not-a-guid","operationId":"{{OperationId}}"}""",
        HttpStatusCode.Accepted
    )]
    [InlineData(
        $$"""{"status":"preparing","operationId":"{{OperationId}}","operationId":null}""",
        HttpStatusCode.Accepted
    )]
    [InlineData(
        $$"""{"status":"preparing","operationId":"{{OperationId}}","operationId":"2276472B-0B6E-4DB9-8C50-0CB8C93B07AA"}""",
        HttpStatusCode.Accepted
    )]
    // An unreadable name beside a status, with no usable id: written before the status (off the lookup path, which
    // reads members from the last one back) and after it (on that path).
    [InlineData("""{"\uD800\uD800":1,"status":"preparing"}""", HttpStatusCode.Accepted)]
    [InlineData("""{"\uD800\uD800":1,"status":"preparing","operationId":"not-a-guid"}""", HttpStatusCode.Accepted)]
    [InlineData("""{"status":"preparing","\uD800\uD800":1}""", HttpStatusCode.Accepted)]
    [InlineData("""{"status":"preparing","operationId":"not-a-guid","\uD800\uD800":1}""", HttpStatusCode.Accepted)]
    // Conflicting ids fail before error_code is read, so a failed status never sets the kind here.
    [InlineData(
        $$"""{"status":"failed","error_code":"preparation_expired","operationId":"{{OperationId}}","operationId":"{{RestoredOperationId}}"}""",
        HttpStatusCode.Accepted
    )]
    // An unreadable name is never an operationId, so it neither hides nor settles the conflict around it.
    [InlineData(
        $$"""{"status":"preparing","operationId":"{{OperationId}}","\uD800\uD800":1,"operationId":"{{RestoredOperationId}}"}""",
        HttpStatusCode.Accepted
    )]
    public async Task PrepareSourcesAsync_InvalidInitialReplyWithoutAValidAcceptedId_HasNoHandle(
        string reply,
        HttpStatusCode status
    )
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, reply, status);
        using var outstanding = new CancellationTokenSource();

        var thrown = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on its first reply", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.StatusCode.Should().Be((int)status);
        thrown.OperationId.Should().BeNull("only one valid id on an accepted reply becomes a handle");
        handler.Requests.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Post);
    }

    [Fact]
    public async Task PrepareSourcesAsync_AcceptedReplyRepeatingTheSameId_PollsThatId()
    {
        // RFC 8259 leaves repeated names to the reader. Members with the same text name one operation, so they are a
        // handle; members that differ in any way are rejected above.
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(
            HttpMethod.Post,
            Path,
            $$"""{"status":"preparing","operationId":"{{OperationId}}","operationId":"{{OperationId}}"}""",
            HttpStatusCode.Accepted
        );
        handler.OnJson(HttpMethod.Get, $"{Path}/{OperationId}", Ready);
        using var outstanding = new CancellationTokenSource();

        var prepared = await client
            .PrepareSourcesAsync(new SandboxSourcePreparationRequest(["team"]), outstanding.Token)
            .WithinAsync("the prepare polling the repeated id", outstanding);

        prepared.OperationId.Should().Be(OperationId);
        handler
            .Requests.Select(request => (request.Method, request.Uri.AbsolutePath))
            .Should()
            .Equal((HttpMethod.Post, Path), (HttpMethod.Get, $"{Path}/{OperationId}"));
    }

    [Fact]
    public async Task PrepareSourcesAsync_AcceptedReplyWithAnUndecodableName_PollsItsOperationId()
    {
        // A name that cannot be decoded (an escaped lone surrogate) is never "operationId", so the id beside it is
        // still the handle. Placed first, it is not on the path of the status lookup either.
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(
            HttpMethod.Post,
            Path,
            $$"""{"\uD800\uD800":1,"status":"preparing","operationId":"{{OperationId}}"}""",
            HttpStatusCode.Accepted
        );
        handler.OnJson(HttpMethod.Get, $"{Path}/{OperationId}", Ready);
        using var outstanding = new CancellationTokenSource();

        var prepared = await client
            .PrepareSourcesAsync(new SandboxSourcePreparationRequest(["team"]), outstanding.Token)
            .WithinAsync("the prepare polling the accepted id", outstanding);

        prepared.OperationId.Should().Be(OperationId);
        handler
            .Requests.Select(request => (request.Method, request.Uri.AbsolutePath))
            .Should()
            .Equal((HttpMethod.Post, Path), (HttpMethod.Get, $"{Path}/{OperationId}"));
    }

    [Theory]
    [InlineData("""{"error":"x","code":403,"error_code":"\uD800"}""")]
    // The lookup reads members from the last one back, so a trailing unreadable name is met before error_code.
    [InlineData("""{"error":"x","code":403,"error_code":"marketplace_access_denied","\uD800\uD800":1}""")]
    [InlineData("""["marketplace_access_denied"]""")]
    [InlineData("\"marketplace_access_denied\"")]
    [InlineData("""{"error":"marketplace_access_denied","code":403}""")]
    [InlineData("""{"error":"x","code":403,"error_code":42}""")]
    [InlineData("""{"error":"x","code":403,"error_code":["marketplace_access_denied"]}""")]
    public async Task PrepareSourcesAsync_AcceptedThenForbiddenWithoutAReadableCode_IsCodelessAuthorizationWithOperationId(
        string body
    )
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(HttpMethod.Get, $"{Path}/{OperationId}", body, HttpStatusCode.Forbidden);
        using var outstanding = new CancellationTokenSource();

        var thrown = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on the poll's 403", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.Authorization);
        thrown.StatusCode.Should().Be(403);
        thrown.ErrorCode.Should().BeNull("a code that cannot be read is no code");
        thrown.OperationId.Should().Be(OperationId);
        thrown.Message.Should().Be("Sandbox gateway returned 403 for preparing sandbox sources.");
        handler.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post, HttpMethod.Get);
    }

    [Fact]
    public async Task PrepareSourcesAsync_AcceptedThenForbiddenWithAnUnreadableNameBeforeTheCode_KeepsTheCode()
    {
        // The code lookup reads members from the last one back and stops at error_code, so a leading unreadable name
        // is never reached.
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            """{"\uD800\uD800":1,"error":"x","code":403,"error_code":"marketplace_access_denied"}""",
            HttpStatusCode.Forbidden
        );
        using var outstanding = new CancellationTokenSource();

        var thrown = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on the poll's 403", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.Authorization);
        thrown.ErrorCode.Should().Be("marketplace_access_denied");
        thrown.OperationId.Should().Be(OperationId);
    }

    [Theory]
    [InlineData($$"""{"status":"failed","error_code":"preparation_expired","operationId":"not-a-guid"}""")]
    [InlineData($$"""{"status":"failed","error_code":"preparation_expired"}""")]
    public async Task PrepareSourcesAsync_AcceptedFailedReplyWithoutAUsableId_TakesItsCodesKind(string reply)
    {
        // A single unusable (or absent) id is no handle, but it does not stop the failed status from being read.
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, reply, HttpStatusCode.Accepted);
        using var outstanding = new CancellationTokenSource();

        var thrown = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on its failed first reply", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.Conflict);
        thrown.ErrorCode.Should().Be("preparation_expired");
        thrown.OperationId.Should().BeNull();
        handler.Requests.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Post);
    }

    /// <summary>The longest wait a .NET timer measures, <c>uint.MaxValue - 1</c> ms, written out rather than read from the SDK.</summary>
    private static readonly TimeSpan S_longestTimerWait = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothPreparationEntryPoints_MaxWaitOneMillisecondPastTheTimerLimit_ThrowWithoutSending(bool resume)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        var tooLong = S_longestTimerWait + TimeSpan.FromMilliseconds(1);

        var act = resume
            ? () => client.ResumeSourcePreparationAsync(OperationId, tooLong)
            : (Func<Task>)(
                () => client.PrepareSourcesAsync(new SandboxSourcePreparationRequest(["team"]) { MaxWait = tooLong })
            );

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>())
            .Which.ParamName.Should()
            .Be(resume ? "maxWait" : "request");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothPreparationEntryPoints_MaxWaitAtTheTimerLimit_IsAccepted(bool resume)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Ready);
        handler.OnJson(HttpMethod.Get, $"{Path}/{OperationId}", Ready);

        var prepared = resume
            ? await client.ResumeSourcePreparationAsync(OperationId, S_longestTimerWait)
            : await client.PrepareSourcesAsync(
                new SandboxSourcePreparationRequest(["team"]) { MaxWait = S_longestTimerWait }
            );

        prepared.Status.Should().Be(SandboxSourcePreparationStatus.Ready);
        handler.Requests.Should().ContainSingle().Which.Method.Should().Be(resume ? HttpMethod.Get : HttpMethod.Post);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task PrepareSourcesAsync_NonPositiveMaxWait_ThrowsWithoutSending(int milliseconds)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());

        var act = () =>
            client.PrepareSourcesAsync(
                new SandboxSourcePreparationRequest(["team"]) { MaxWait = TimeSpan.FromMilliseconds(milliseconds) }
            );

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("request");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothPreparationEntryPoints_CallerCancelsWithItsLinkHeldBackOnceTheReadyBodyIsRead_PropagatesCancellation(
        bool resume
    )
    {
        // The ready body has been read in full; the caller cancels, and a callback the caller registered on its own
        // token after the SDK linked it runs first and holds the link back until the call is over. Every linked token
        // still reads as live, so only the caller's own token shows that the caller stopped waiting.
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        using var cts = new CancellationTokenSource();
        using var callbackEntered = new ManualResetEventSlim();
        using var callOver = new ManualResetEventSlim();
        Task? cancelling = null;
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.On(
            request => request.Method == HttpMethod.Get,
            get =>
                ReadyThen(() =>
                {
                    _ = cts.Token.Register(() =>
                    {
                        callbackEntered.Set();
                        // No timeout: releasing the link while the call still runs would let a check of the linked
                        // token pass. The finally below always sets callOver.
                        callOver.Wait();
                    });
                    cancelling = Task.Run(cts.Cancel);
                    callbackEntered.Wait(Watchdog.Limit).Should().BeTrue("the caller's callback holds the link back");
                })
        );

        Exception? thrown;
        try
        {
            thrown = await Record
                .ExceptionAsync(() =>
                    resume
                        ? client.ResumeSourcePreparationAsync(OperationId, ct: cts.Token)
                        : client.PrepareSourcesAsync(new SandboxSourcePreparationRequest(["team"]), cts.Token)
                )
                .WaitAsync(Watchdog.Limit);
        }
        finally
        {
            callOver.Set();
        }

        await cancelling!.WaitAsync(Watchdog.Limit);
        thrown.Should().BeAssignableTo<OperationCanceledException>("caller cancellation is never a SandboxException");
        handler
            .Requests.Select(request => request.Method)
            .Should()
            .Equal(resume ? [HttpMethod.Get] : [HttpMethod.Post, HttpMethod.Get]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothPreparationEntryPoints_CallerCancelsWhileTheReadyResponseIsDisposed_PropagatesCancellation(
        bool resume
    )
    {
        // A borrowed handler's response cancels the caller as the SDK disposes it, once the reply was converted.
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        using var cts = new CancellationTokenSource();
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.On(request => request.Method == HttpMethod.Get, _ => new DisposeHookResponse(Ready, cts.Cancel));

        var thrown = await Record
            .ExceptionAsync(() =>
                resume
                    ? client.ResumeSourcePreparationAsync(OperationId, ct: cts.Token)
                    : client.PrepareSourcesAsync(new SandboxSourcePreparationRequest(["team"]), cts.Token)
            )
            .WaitAsync(Watchdog.Limit);

        cts.IsCancellationRequested.Should().BeTrue("the response's disposal cancelled the caller");
        thrown.Should().BeAssignableTo<OperationCanceledException>("caller cancellation is never a SandboxException");
        handler
            .Requests.Select(request => request.Method)
            .Should()
            .Equal(resume ? [HttpMethod.Get] : [HttpMethod.Post, HttpMethod.Get]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothPreparationEntryPoints_WallClockStepsPastMaxWaitWhileTheReadyReplyIsRead_ReturnsReady(
        bool resume
    )
    {
        // The wall clock steps forward past MaxWait (an NTP or manual adjustment) while no time has elapsed: the
        // valid reply is returned, not discarded as a timeout.
        var clock = new ScriptedClock();
        var (client, handler) = TestSupport.CreateBorrowedClient(transportTimeout: S_transportTimeout, clock: clock);
        var maxWait = TimeSpan.FromMinutes(1);
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.On(request => request.Method == HttpMethod.Get, _ => ReadyThen(() => clock.Offset = maxWait * 2));
        using var outstanding = new CancellationTokenSource();

        var prepared = await (
            resume
                ? client.ResumeSourcePreparationAsync(OperationId, maxWait, outstanding.Token)
                : client.PrepareSourcesAsync(
                    new SandboxSourcePreparationRequest(["team"]) { MaxWait = maxWait },
                    outstanding.Token
                )
        ).WithinAsync("the preparation returning across a wall-clock step", outstanding);

        prepared.Status.Should().Be(SandboxSourcePreparationStatus.Ready);
        prepared.OperationId.Should().Be(OperationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothPreparationEntryPoints_MaxWaitElapsesWhileTheReadyReplyIsRead_IsTransportTimeoutWithOperationId(
        bool resume
    )
    {
        // MaxWait elapses while the ready body is read, before the budget's timer has fired: the reply is not
        // returned, and the timeout keeps the saved id so the caller can resume.
        var clock = new ScriptedClock();
        var (client, handler) = TestSupport.CreateBorrowedClient(transportTimeout: S_transportTimeout, clock: clock);
        var maxWait = TimeSpan.FromMinutes(1);
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.On(request => request.Method == HttpMethod.Get, _ => ReadyThen(() => clock.Elapsed = maxWait));
        using var outstanding = new CancellationTokenSource();

        var thrown = await CatchAsync(() =>
                resume
                    ? client.ResumeSourcePreparationAsync(OperationId, maxWait, outstanding.Token)
                    : client.PrepareSourcesAsync(
                        new SandboxSourcePreparationRequest(["team"]) { MaxWait = maxWait },
                        outstanding.Token
                    )
            )
            .WithinAsync("the preparation failing at its maxWait", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.TransportTimeout);
        thrown.Message.Should().Be($"Sandbox gateway did not finish preparing sandbox sources within {maxWait}.");
        thrown.OperationId.Should().Be(OperationId, "the saved id lets the caller resume");
    }

    [Fact]
    public async Task PrepareSourcesAsync_PendingPollWithALeadingUnreadableName_FollowsTheRestoredId()
    {
        // Placed first, the unreadable name is not on the path of the status or the operationId lookup.
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            $$"""{"\uD800\uD800":1,"status":"preparing","operationId":"{{RestoredOperationId}}"}"""
        );
        handler.OnJson(HttpMethod.Get, $"{Path}/{RestoredOperationId}", Ready);
        using var outstanding = new CancellationTokenSource();

        var prepared = await client
            .PrepareSourcesAsync(new SandboxSourcePreparationRequest(["team"]), outstanding.Token)
            .WithinAsync("the prepare following the restored id", outstanding);

        prepared.OperationId.Should().Be(RestoredOperationId);
        handler
            .Requests.Select(request => (request.Method, request.Uri.AbsolutePath))
            .Should()
            .Equal(
                (HttpMethod.Post, Path),
                (HttpMethod.Get, $"{Path}/{OperationId}"),
                (HttpMethod.Get, $"{Path}/{RestoredOperationId}")
            );
    }

    [Theory]
    [InlineData("""{"error":"x","code":400,"error_code":"unknown_marketplace","available":["team","\uD800"]}""")]
    [InlineData(
        """{"error":"x","code":400,"error_code":"unknown_marketplace","available":["team"],"unknown":[{"\uD800\uD800":1}]}"""
    )]
    public async Task PrepareSourcesAsync_AcceptedThenErrorWithAnUnreadableAlias_KeepsTheCodeAndOperationId(string body)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(HttpMethod.Get, $"{Path}/{OperationId}", body, HttpStatusCode.BadRequest);
        using var outstanding = new CancellationTokenSource();

        var thrown = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on the poll's 400", outstanding);

        thrown.StatusCode.Should().Be(400);
        thrown.ErrorCode.Should().Be("unknown_marketplace");
        thrown.OperationId.Should().Be(OperationId);
        thrown.AvailableMarketplaces.Should().Equal(["team"], "an alias that cannot be read is skipped");
        handler.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post, HttpMethod.Get);
    }

    [Fact]
    public async Task PrepareSourcesAsync_AcceptedThenUnknownCharset_IsProtocolWithOperationId()
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.On(request => request.Method == HttpMethod.Get, _ => WithCharset(Ready, "x-bogus"));
        using var outstanding = new CancellationTokenSource();

        var thrown = await PrepareAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the prepare failing on its poll's charset", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.StatusCode.Should().Be(200);
        thrown.OperationId.Should().Be(OperationId);
        handler.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post, HttpMethod.Get);
    }

    [Theory]
    [InlineData("x-bogus", typeof(InvalidOperationException))]
    [InlineData("utf-7", typeof(NotSupportedException))]
    public async Task ResumeSourcePreparationAsync_UndecodableCharset_IsProtocolWithTheSavedId(
        string charset,
        Type decoderCause
    )
    {
        // x-bogus is unknown to the runtime; UTF-7 is known but disabled since .NET 5.
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.On(request => request.Method == HttpMethod.Get, _ => WithCharset(Ready, charset));
        using var outstanding = new CancellationTokenSource();

        var thrown = await ResumeAndCatchAsync(client, outstanding.Token)
            .WithinAsync("the resume failing on its reply's charset", outstanding);

        thrown.Kind.Should().Be(SandboxErrorKind.Protocol);
        thrown.StatusCode.Should().Be(200);
        thrown.OperationId.Should().Be(OperationId);
        InnerChain(thrown).Select(cause => cause.GetType()).Should().Contain(decoderCause);
        var sent = handler.Requests.Should().ContainSingle().Subject;
        sent.Method.Should().Be(HttpMethod.Get);
        sent.Uri.AbsolutePath.Should().Be($"{Path}/{OperationId}");
    }

    /// <summary>A 200 whose Content-Type names <paramref name="charset"/>.</summary>
    private static HttpResponseMessage WithCharset(string json, string charset)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"application/json; charset={charset}");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>The inner exceptions below <paramref name="error"/>, nearest first.</summary>
    private static IEnumerable<Exception> InnerChain(Exception error)
    {
        for (var cause = error.InnerException; cause is not null; cause = cause.InnerException)
        {
            yield return cause;
        }
    }

    /// <summary>A POST accepted as <see cref="OperationId"/>, restored as <see cref="RestoredOperationId"/>, then <paramref name="reply"/>.</summary>
    private static (SandboxClient Client, FakeGatewayHandler Handler) RestoredThen(string reply)
    {
        var (client, handler) = TestSupport.CreateBorrowedClient(clock: new ScriptedClock());
        handler.OnJson(HttpMethod.Post, Path, Preparing, HttpStatusCode.Accepted);
        handler.OnJson(
            HttpMethod.Get,
            $"{Path}/{OperationId}",
            $$"""{"status":"preparing","operationId":"{{RestoredOperationId}}"}"""
        );
        handler.OnJson(HttpMethod.Get, $"{Path}/{RestoredOperationId}", reply);
        return (client, handler);
    }

    /// <summary>A 200 carrying <see cref="Ready"/> that runs <paramref name="atEnd"/> once its body has been read in full.</summary>
    private static HttpResponseMessage ReadyThen(Action atEnd) =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(
                new ScriptedBodyStream(Encoding.UTF8.GetBytes(Ready), chunkSize: 4096) { OnEnd = atEnd }
            ),
        };

    /// <summary>A 200 carrying a JSON body that runs a hook once, as the response is disposed.</summary>
    private sealed class DisposeHookResponse : HttpResponseMessage
    {
        private Action? _onDispose;

        public DisposeHookResponse(string json, Action onDispose)
            : base(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json");
            _onDispose = onDispose;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _onDispose, null)?.Invoke();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>A 200 whose body breaks after its first bytes, as a reset connection does mid-download.</summary>
    private static HttpResponseMessage BrokenOkBody() =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(
                new ScriptedBodyStream("{\"status\":\"ready\""u8.ToArray(), chunkSize: 8) { FailAfterBytes = 8 }
            ),
        };

    /// <summary>Hangs every GET until its token fires; the returned task completes once a GET has arrived.</summary>
    private static TaskCompletionSource HangOnGet(FakeGatewayHandler handler)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.OnHang(request =>
        {
            if (request.Method != HttpMethod.Get)
            {
                return false;
            }

            arrived.TrySetResult();
            return true;
        });
        return arrived;
    }

    private static Func<Task> PrepareSources(SandboxClient client, CancellationToken ct = default) =>
        () => client.PrepareSourcesAsync(new SandboxSourcePreparationRequest(["team"]), ct);

    private static Func<Task> PrepareSelection(SandboxClient client) =>
        () => client.PrepareMarketplacePluginSelectionAsync(["team"], [new("team", "chosen")]);

    private static Task<SandboxException> PrepareAndCatchAsync(SandboxClient client, CancellationToken ct = default) =>
        CatchAsync(PrepareSources(client, ct));

    private static Task<SandboxException> ResumeAndCatchAsync(SandboxClient client, CancellationToken ct = default) =>
        CatchAsync(() => client.ResumeSourcePreparationAsync(OperationId, ct: ct));

    private static async Task<SandboxException> CatchAsync(Func<Task> call) =>
        (await Record.ExceptionAsync(call)).Should().BeOfType<SandboxException>().Subject;
}
