using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using AchieveAi.LmDotnetTools.LmCore.Utils;

namespace AchieveAi.LmDotnetTools.LmCore.Models;

[JsonConverter(typeof(UsageShadowPropertiesJsonConverter))]
public record Usage
{
    /// <summary>
    ///     The <see cref="ExtraProperties" /> key naming the model that actually served this usage. The usage
    ///     ledger books spend to it when it is set; model fallback sets it on a fallback's reply.
    /// </summary>
    public const string ModelExtraProperty = "model";

    /// <summary>
    ///     The <see cref="ExtraProperties" /> key naming the <see cref="Core.PromptCachingMode" /> a fallback's
    ///     request was sent with. Model fallback sets it on a fallback's reply; any other reply was sent with
    ///     the caller's own mode and carries none.
    /// </summary>
    public const string PromptCachingModeExtraProperty = "prompt_caching_mode";

    /// <summary>
    ///     The <see cref="ExtraProperties" /> key set when the provider cut the answer short, naming its reason
    ///     (such as <c>max_output_tokens</c>). Absent on a finished answer.
    /// </summary>
    public const string IncompleteReasonExtraProperty = "incomplete_reason";

    [JsonPropertyName("prompt_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PromptTokens { get; init; }

    [JsonPropertyName("completion_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CompletionTokens { get; init; }

    [JsonPropertyName("total_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int TotalTokens { get; init; }

    [JsonPropertyName("total_cost")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double? TotalCost { get; init; }

    // OpenAI-style nested token details - generic approach
    [JsonPropertyName("input_tokens_details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InputTokenDetails? InputTokenDetails { get; init; }

    [JsonPropertyName("output_tokens_details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutputTokenDetails? OutputTokenDetails { get; init; }

    // Unified access properties for convenience
    [JsonIgnore]
    public int TotalReasoningTokens => OutputTokenDetails?.ReasoningTokens ?? 0;

    [JsonIgnore]
    public int TotalCachedTokens => InputTokenDetails?.CachedTokens ?? 0;

    [JsonIgnore]
    public ImmutableDictionary<string, object?> ExtraProperties { get; init; } =
        ImmutableDictionary<string, object?>.Empty;

    /// <summary>
    ///     Returns a copy with the nested cached/reasoning detail objects populated from raw counts.
    ///     A non-positive count leaves the corresponding detail untouched. Centralizes the
    ///     provider → core token-detail mapping so every provider surfaces details the same way.
    /// </summary>
    public Usage WithTokenDetails(int cachedTokens, int reasoningTokens)
    {
        return this with
        {
            InputTokenDetails =
                cachedTokens > 0
                    ? (InputTokenDetails ?? new InputTokenDetails()) with
                    {
                        CachedTokens = cachedTokens,
                    }
                    : InputTokenDetails,
            OutputTokenDetails =
                reasoningTokens > 0 ? new OutputTokenDetails { ReasoningTokens = reasoningTokens } : OutputTokenDetails,
        };
    }

    public Usage SetExtraProperty<T>(string key, T value)
    {
        var rv = this;
        if (ExtraProperties == null)
        {
            rv = this with { ExtraProperties = ImmutableDictionary<string, object?>.Empty };
        }

        rv = rv with { ExtraProperties = rv.ExtraProperties.Add(key, value) };
        return rv;
    }

    public T? GetExtraProperty<T>(string key)
    {
        if (ExtraProperties == null)
        {
            return default;
        }

        if (ExtraProperties.TryGetValue(key, out var value) && value is not null)
        {
            if (value is JsonElement jsonElement)
            {
                if (jsonElement.ValueKind == JsonValueKind.Null)
                {
                    return default;
                }

                if (typeof(T) == typeof(string))
                {
                    return (T)(object)jsonElement.GetString()!;
                }

                if (typeof(T) == typeof(int))
                {
                    return (T)(object)jsonElement.GetInt32();
                }

                if (typeof(T) == typeof(double))
                {
                    return (T)(object)jsonElement.GetDouble();
                }

                if (typeof(T) == typeof(bool))
                {
                    return (T)(object)jsonElement.GetBoolean();
                }
            }

            return (T)value!;
        }

        return default;
    }
}

/// <summary>
///     OpenAI-style input token details structure
/// </summary>
public record InputTokenDetails
{
    [JsonPropertyName("cached_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CachedTokens { get; init; }

    /// <summary>
    ///     Responses cache writes already included in <see cref="Usage.PromptTokens" />. Null when unobserved.
    /// </summary>
    [JsonPropertyName("responses_cache_write_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ResponsesCacheWriteTokens { get; init; }

    /// <summary>
    ///     The 12-hour share of Responses cache writes. Null when the provider does not supply a valid TTL split.
    /// </summary>
    [JsonPropertyName("responses_cache_write_12h_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ResponsesCacheWrite12hTokens { get; init; }
}

/// <summary>
///     OpenAI-style output token details structure
/// </summary>
public record OutputTokenDetails
{
    [JsonPropertyName("reasoning_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ReasoningTokens { get; init; }
}
