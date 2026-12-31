using AchieveAi.LmDotnetTools.LmCore.Core;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Compaction;

/// <summary>How both built-in summarizers let the host shape a call's options.</summary>
internal static class CheckpointSummaryCallOptions
{
    /// <summary>
    ///     <paramref name="options" /> as <paramref name="shape" /> changed them, with the model, the output limit and the
    ///     tools put back: the retry after a cut-off answer, the usage record and the cached prefix are built on those.
    /// </summary>
    public static GenerateReplyOptions Shaped(
        this GenerateReplyOptions options,
        Func<GenerateReplyOptions, GenerateReplyOptions>? shape
    ) =>
        shape?.Invoke(options) is { } shaped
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
