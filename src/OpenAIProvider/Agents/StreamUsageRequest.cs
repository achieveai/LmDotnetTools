namespace AchieveAi.LmDotnetTools.OpenAIProvider.Agents;

/// <summary>
///     When <see cref="OpenClient" /> asks a provider to report token usage at the end of a stream, through
///     <c>stream_options.include_usage</c>.
/// </summary>
public enum StreamUsageRequest
{
    /// <summary>Only a provider known to support the field: OpenAI, Groq, Cerebras and DeepSeek.</summary>
    ByProvider,

    /// <summary>Every provider. One that refuses unknown fields answers 400.</summary>
    Always,

    /// <summary>No provider.</summary>
    Never,
}
