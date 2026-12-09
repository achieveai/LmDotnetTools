using System.Net;
using CodeReviewDaemon.Sample.Agents;
using CodeReviewDaemon.Sample.Tests.Infrastructure;

namespace CodeReviewDaemon.Sample.Tests.Agents;

/// <summary>
/// The two reads that decide whether a bound conversation the host no longer lists may be replaced: whether the host
/// still serves it, and whether the host enforces access, so that its "unknown" can also mean another app's.
/// Only an answer that says so returns; anything else throws, so the review stops before it claims a slot.
/// </summary>
public sealed class LmStreamingS2SClientLostThreadTests
{
    /// <summary>
    /// Each answer to the recursive tree probe on its own row. Only 404 <c>unknown_thread</c> reads as not served, and
    /// only 503 <c>hierarchy_busy</c> as a busy served tree. Any other failure, a body that is not a JSON object
    /// included, throws the status error.
    /// </summary>
    [Theory]
    [InlineData("served", 200, """{"schemaVersion":1,"nodes":[]}""", true)]
    [InlineData("unknown-thread", 404, """{"error":"Conversation 't1' not found.","code":"unknown_thread"}""", false)]
    [InlineData("404-other-code", 404, """{"code":"route_missing"}""", null)]
    [InlineData("bare-404", 404, "", null)]
    [InlineData("404-array-body", 404, "[]", null)]
    [InlineData("busy", 503, """{"code":"hierarchy_busy"}""", true)]
    [InlineData("503-other-code", 503, """{"code":"sandbox_busy"}""", null)]
    [InlineData("server-error", 500, """{"code":"unknown_thread"}""", null)]
    public async Task The_tree_probe_reads_only_unknown_thread_as_gone_and_throws_on_any_other_failure(
        string answer,
        int status,
        string body,
        bool? served
    )
    {
        var handler = new FakeHttpMessageHandler().OnJson(HttpMethod.Get, "/subagents", body, (HttpStatusCode)status);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var probe = () =>
            new LmStreamingS2SClient(http, null, null, null).IsConversationServedAsync("t1", CancellationToken.None);

        if (served is { } expected)
        {
            (await probe()).Should().Be(expected, answer);
        }
        else
        {
            _ = await probe.Should().ThrowExactlyAsync<HttpRequestException>(answer);
        }
        handler
            .Requests.Should()
            .ContainSingle()
            .Which.Uri.PathAndQuery.Should()
            .Be("/api/conversations/t1/subagents?recursive=true");
    }

    /// <summary>
    /// A stopped batch cancels the review, and the probe it is waiting on stops with it: the caller's token reaches the
    /// probe's request, so a slow host cannot hold a stopping run for the HTTP client's own timeout.
    /// </summary>
    [Fact]
    public async Task The_callers_cancellation_reaches_the_tree_probe_request()
    {
        var handler = new HeldHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var cancellation = new CancellationTokenSource();
        var probe = new LmStreamingS2SClient(http, null, null, null).IsConversationServedAsync(
            "t1",
            cancellation.Token
        );
        var sent = await handler.Sent.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await cancellation.CancelAsync();

        // Bounded: a request the caller's token never reached would wait out the client's 100 s timeout instead.
        var stopped = () => probe.WaitAsync(TimeSpan.FromSeconds(10));
        _ = await stopped.Should().ThrowAsync<OperationCanceledException>();
        sent.IsCancellationRequested.Should().BeTrue("the probe's request carries the caller's token");
    }

    // Holds every request until its token is cancelled, and hands the test that token.
    private sealed class HeldHandler : HttpMessageHandler
    {
        public TaskCompletionSource<CancellationToken> Sent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            _ = Sent.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// The host's identity configuration says whether it enforces access. A host without the route predates identity
    /// and hides nothing; any other failure throws, and a body without a boolean <c>enforce</c> is a contract error.
    /// </summary>
    [Theory]
    [InlineData("enforced", 200, """{"enforce":true,"clientId":"spa","authority":null,"scopes":[]}""", "true")]
    [InlineData("not-enforced", 200, """{"enforce":false,"clientId":null,"authority":null,"scopes":[]}""", "false")]
    [InlineData("no-route", 404, "", "false")]
    [InlineData("server-error", 500, """{"enforce":false}""", "http")]
    [InlineData("array-body", 200, """[{"enforce":true}]""", "contract")]
    [InlineData("string-flag", 200, """{"enforce":"true"}""", "contract")]
    [InlineData("not-json", 200, "<html>", "contract")]
    public async Task Access_enforcement_is_read_from_the_hosts_identity_configuration(
        string answer,
        int status,
        string body,
        string outcome
    )
    {
        var handler = new FakeHttpMessageHandler().OnJson(
            HttpMethod.Get,
            "/api/identity/config",
            body,
            (HttpStatusCode)status
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var read = () => new LmStreamingS2SClient(http, null, null, null).IsAccessEnforcedAsync(CancellationToken.None);

        switch (outcome)
        {
            case "http":
                _ = await read.Should().ThrowExactlyAsync<HttpRequestException>(answer);
                break;
            case "contract":
                _ = await read.Should()
                    .ThrowExactlyAsync<ReviewHostContractException>(answer)
                    .WithMessage("*no boolean 'enforce'*");
                break;
            default:
                (await read()).Should().Be(outcome == "true", answer);
                break;
        }
        handler.Requests.Should().ContainSingle().Which.Uri.PathAndQuery.Should().Be("/api/identity/config");
    }
}
