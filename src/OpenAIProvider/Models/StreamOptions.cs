using System.Text.Json.Serialization;

namespace AchieveAi.LmDotnetTools.OpenAIProvider.Models;

/// <summary>The <c>stream_options</c> of a streamed chat completion.</summary>
public record StreamOptions
{
    /// <summary>
    ///     Asks for one more chunk before <c>[DONE]</c>, with no choices and the token usage of the whole request.
    /// </summary>
    [JsonPropertyName("include_usage")]
    public bool IncludeUsage { get; init; }
}
