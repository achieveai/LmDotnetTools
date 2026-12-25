using System.Net;

namespace AchieveAi.LmDotnetTools.LmCore.Http;

/// <summary>
///     A provider answered with a failed HTTP status. The message holds the status and the provider's error code
///     and type; the response body is only behind <see cref="GetProviderText" />.
/// </summary>
public sealed class ProviderHttpException : HttpRequestException, IProviderError
{
    private readonly string? _responseBody;

    /// <summary>Creates the failure for a response with <paramref name="statusCode" />.</summary>
    /// <param name="statusCode">The response's status.</param>
    /// <param name="reasonPhrase">The response's reason phrase.</param>
    /// <param name="responseBody">The response's body, or null when it could not be read.</param>
    public ProviderHttpException(HttpStatusCode statusCode, string? reasonPhrase, string? responseBody)
        : this(statusCode, reasonPhrase, responseBody, ProviderErrorIdentity.FromBody(responseBody)) { }

    private ProviderHttpException(
        HttpStatusCode statusCode,
        string? reasonPhrase,
        string? responseBody,
        ProviderErrorIdentity identity
    )
        : base(
            identity.AppendTo($"HTTP request failed with status {statusCode} ({reasonPhrase})"),
            inner: null,
            statusCode
        )
    {
        _responseBody = responseBody;
        ErrorCode = identity.Code;
        ErrorType = identity.Type;
    }

    /// <inheritdoc />
    public string? ErrorCode { get; }

    /// <inheritdoc />
    public string? ErrorType { get; }

    /// <inheritdoc />
    public string? GetProviderText() => _responseBody;
}
