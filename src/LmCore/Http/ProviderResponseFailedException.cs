using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Models;

namespace AchieveAi.LmDotnetTools.LmCore.Http;

/// <summary>
///     A provider accepted a request (the HTTP call succeeded), then reported in the stream that the response
///     failed. Not an <see cref="HttpRequestException" />: there is no failed status, the provider may have
///     charged for the tokens in <see cref="Usage" />, and resending is the caller's decision.
/// </summary>
public sealed class ProviderResponseFailedException : Exception, IProviderError
{
    private readonly string? _providerText;

    /// <summary>Creates the failure from the event the provider sent.</summary>
    /// <param name="payload">The object that holds the error: <c>{"error":{"code","message"}}</c>, or the error itself.</param>
    /// <param name="usage">The usage the event reported, or null.</param>
    public ProviderResponseFailedException(JsonElement payload, Usage? usage = null)
        : this(ProviderErrorIdentity.FromJson(payload), ReadMessage(payload), usage) { }

    private ProviderResponseFailedException(ProviderErrorIdentity identity, string? providerText, Usage? usage)
        : base(identity.AppendTo("The provider reported that the response failed"))
    {
        _providerText = providerText;
        ErrorCode = identity.Code;
        ErrorType = identity.Type;
        Usage = usage;
    }

    /// <inheritdoc />
    public string? ErrorCode { get; }

    /// <inheritdoc />
    public string? ErrorType { get; }

    /// <summary>The usage the provider reported for the failed response, or null when it reported none.</summary>
    public Usage? Usage { get; }

    /// <inheritdoc />
    public string? GetProviderText() => _providerText;

    private static string? ReadMessage(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var error =
            payload.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : payload;
        // The raw text: decoding throws on a broken escape, which a message cut inside an emoji has.
        return error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetRawText()
            : null;
    }
}
