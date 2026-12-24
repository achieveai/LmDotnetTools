using System.Net;
using System.Text;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmTestUtils;
using AchieveAi.LmDotnetTools.LmTestUtils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace AchieveAi.LmDotnetTools.LmCore.Tests.Http;

/// <summary>
///     A provider's error can quote the user's prompt. The exceptions raised for one say the status and the
///     provider's error code and type; the provider's text stays out of their message, their
///     <see cref="Exception.ToString" /> and the log, and is read only through
///     <see cref="IProviderError.GetProviderText" />.
/// </summary>
public class ProviderErrorTextTests
{
    private const string Secret = "SECRET-PROMPT-TEXT";

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    public async Task ExecuteHttpWithRetryAsync_FailedStatus_KeepsTheBodyOutOfTheMessageAndTheLog(
        HttpStatusCode status,
        int expectedRequests
    )
    {
        // 400 fails at once; 503 also goes through the retry warning, which logs its own exception.
        const string body =
            $$$"""{"error":{"message":"Invalid prompt: {{{Secret}}}","type":"invalid_request_error","code":"invalid_prompt"}}""";
        var requests = 0;
        using var httpClient = new HttpClient(
            FakeHttpMessageHandler.CreateSimpleHandler(_ =>
            {
                requests++;
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
            })
        );
        var logger = new CapturingLogger<ProviderErrorTextTests>();
        var retryOptions = RetryOptions.FastForTests with { MaxRetries = 1 };

        var act = () =>
            HttpRetryHelper.ExecuteHttpWithRetryAsync(
                () => httpClient.GetAsync("http://localhost/test"),
                response => response.Content.ReadAsStringAsync(),
                logger,
                retryOptions
            );

        var thrown = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        thrown.ToString().Should().NotContain(Secret);
        thrown.StatusCode.Should().Be(status);
        thrown.Message.Should().Contain(status.ToString()).And.Contain("invalid_prompt, type: invalid_request_error");
        var providerError = thrown.Should().BeAssignableTo<IProviderError>().Subject;
        providerError.ErrorCode.Should().Be("invalid_prompt");
        providerError.ErrorType.Should().Be("invalid_request_error");
        providerError.GetProviderText().Should().Be(body);

        requests.Should().Be(expectedRequests);
        foreach (var level in Enum.GetValues<LogLevel>())
        {
            logger.CountAtLevel(level, Secret).Should().Be(0);
            logger.CountAtLevelWithExceptionText(level, Secret).Should().Be(0);
        }
    }

    [Theory]
    [InlineData(
        """{"error":{"code":"model_not_found","type":"invalid_request_error"}}""",
        "model_not_found",
        "invalid_request_error"
    )]
    [InlineData("""{"type":"error","error":{"type":"overloaded_error"}}""", null, "overloaded_error")]
    [InlineData("""{"error":{"code":400,"message":"x"}}""", "400", null)]
    [InlineData("""{"code":"rate_limit_exceeded","type":"tokens"}""", "rate_limit_exceeded", "tokens")]
    [InlineData("""{"type":"error","code":"server_error"}""", "server_error", null)]
    // A sentence in either field could quote the prompt, so only something shaped like an identifier is kept.
    [InlineData("""{"error":{"code":"Cannot answer: my secret question","type":"a\nb"}}""", null, null)]
    [InlineData(
        """{"error":{"code":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}""",
        null,
        null
    )]
    // Half an emoji: decoding this string throws.
    [InlineData("""{"error":{"code":"\ud83d","type":"tokens"}}""", null, "tokens")]
    [InlineData("""{"error":"it broke"}""", null, null)]
    [InlineData("""["not","an","error"]""", null, null)]
    [InlineData("<html>502 Bad Gateway</html>", null, null)]
    [InlineData("", null, null)]
    [InlineData(null, null, null)]
    public void FromBody_KeepsOnlyIdentifiers(string? body, string? code, string? type)
    {
        var identity = ProviderErrorIdentity.FromBody(body);

        (identity.Code, identity.Type).Should().Be((code, type));
    }

    [Fact]
    public void ProviderResponseFailedException_KeepsTheProviderTextOutOfItsMessage()
    {
        using var response = JsonDocument.Parse(
            $$$"""{"id":"resp_1","error":{"code":"server_error","message":"{{{Secret}}}"}}"""
        );

        var failure = new ProviderResponseFailedException(response.RootElement);

        failure.ToString().Should().Contain("server_error").And.NotContain(Secret);
        failure.GetProviderText().Should().Contain(Secret);
        failure.Usage.Should().BeNull();
    }
}
