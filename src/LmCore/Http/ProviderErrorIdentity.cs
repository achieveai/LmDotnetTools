using System.Text.Json;

namespace AchieveAi.LmDotnetTools.LmCore.Http;

/// <summary>
///     The code and type of a provider's error, safe to log. A value is kept only when it looks like an
///     identifier, so a sentence in either field (which could quote the user's prompt) is dropped.
/// </summary>
public readonly record struct ProviderErrorIdentity
{
    private const int MaxIdentifierLength = 64;

    private ProviderErrorIdentity(string? code, string? type)
    {
        Code = code;
        Type = type;
    }

    /// <summary>The provider's error code, or null.</summary>
    public string? Code { get; }

    /// <summary>The provider's error type, or null.</summary>
    public string? Type { get; }

    /// <summary>Reads the identity from an error response body; empty when the body is not a JSON error.</summary>
    public static ProviderErrorIdentity FromBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return FromJson(document.RootElement);
        }
        catch (JsonException)
        {
            // An HTML page or plain text: the status is all there is to report.
            return default;
        }
    }

    /// <summary>
    ///     Reads the identity from <c>{"error":{"code","type"}}</c>, or from the same fields on
    ///     <paramref name="payload" /> itself when it holds no error object.
    /// </summary>
    public static ProviderErrorIdentity FromJson(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return default;
        }

        if (payload.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            return new ProviderErrorIdentity(ReadIdentifier(error, "code"), ReadIdentifier(error, "type"));
        }

        // {"type":"error", ...} only says that this is an error.
        var type = ReadIdentifier(payload, "type");
        return new ProviderErrorIdentity(ReadIdentifier(payload, "code"), type == "error" ? null : type);
    }

    /// <summary>
    ///     <paramref name="message" />, followed by the code and type when the provider sent them.
    /// </summary>
    internal string AppendTo(string message) =>
        (Code, Type) switch
        {
            (null, null) => message,
            (null, _) => $"{message}. Provider error type: {Type}",
            (_, null) => $"{message}. Provider error code: {Code}",
            _ => $"{message}. Provider error code: {Code}, type: {Type}",
        };

    /// <summary>
    ///     Reads <paramref name="property" /> when its value looks like an identifier (see the type's summary),
    ///     else null.
    /// </summary>
    public static string? ReadIdentifier(JsonElement parent, string property)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(property, out var value))
        {
            return null;
        }

        // OpenRouter sends the HTTP status as a number. The raw text, because decoding a string throws on a
        // broken escape; an escape never belongs in an identifier, and the check below drops it.
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetRawText()[1..^1],
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };

        return
            text.Length is > 0 and <= MaxIdentifierLength
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            ? text
            : null;
    }
}
