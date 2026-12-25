using System.Net;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmEmbeddings.Models;
using Xunit;

namespace LmEmbeddings.Tests.Models;

public class EmbeddingServiceResultTests
{
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    // The code holds a 5, which must not read as a server error.
    [InlineData(HttpStatusCode.BadRequest, false)]
    public void FromException_FailedStatus_IsRetryableByItsStatus_AndHidesTheProvidersText(
        HttpStatusCode status,
        bool retryable
    )
    {
        var failure = new ProviderHttpException(
            status,
            null,
            """{"error":{"code":"e500","message":"SECRET-DOCUMENT"}}"""
        );

        var error = EmbeddingServiceResult<string>.FromException(failure, "request-1").Error;

        Assert.NotNull(error);
        Assert.Equal(retryable, error.IsRetryable);
        Assert.Contains("e500", error.Message);
        Assert.DoesNotContain("SECRET-DOCUMENT", $"{error.Message} {error.Details}");
    }
}
