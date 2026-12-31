using AchieveAi.LmDotnetTools.LmCore.Core;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Compaction;

/// <summary>How both built-in summarizers let the host shape a call's options.</summary>
internal static class CheckpointSummaryCallOptions
{
    /// <summary>
    ///     <paramref name="options" /> as <paramref name="shape" /> changed them, with the model, the output limit and the
    ///     tools put back: the retry after a cut-off answer, the usage record and the cached prefix are built on those.
    ///     The hook does not get the tools at all. They are the loop's own objects, which it could change in place.
    /// </summary>
    public static GenerateReplyOptions Shaped(
        this GenerateReplyOptions options,
        Func<GenerateReplyOptions, GenerateReplyOptions>? shape
    ) =>
        shape?.Invoke(options with { Functions = null, BuiltInTools = null, ToolChoice = null }) is { } shaped
            ? shaped with
            {
                ModelId = options.ModelId,
                MaxToken = options.MaxToken,
                Functions = options.Functions,
                BuiltInTools = options.BuiltInTools,
                ToolChoice = options.ToolChoice,
            }
            : options;
}
