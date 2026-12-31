using AchieveAi.LmDotnetTools.LmCore.Messages;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Compaction;

/// <summary>Why a summary call that did answer gave nothing usable (<see cref="CheckpointSummaryException.Failure" />).</summary>
public static class CheckpointSummaryFailures
{
    /// <summary>The answer reached the output-token limit before its JSON was complete.</summary>
    public const string CutOff = "cut_off";

    /// <summary>The model wrote no visible text: thinking only, or nothing.</summary>
    public const string NoText = "no_text";

    /// <summary>The text holds no JSON object.</summary>
    public const string NoJson = "no_json";

    /// <summary>The text holds something that starts and ends like an object but is not valid JSON.</summary>
    public const string InvalidJson = "invalid_json";

    /// <summary>The object has no readable narrative, the one field a checkpoint cannot do without.</summary>
    public const string NoNarrative = "no_narrative";

    /// <summary>The model called a tool instead of answering.</summary>
    public const string ToolCalled = "tool_called";
}

/// <summary>
///     The summary model answered, but no checkpoint can be built from the answer. It carries what the call used, so a
///     failed call is still paid for in the ledger, and sizes that say why it failed. It never carries reply text: a
///     reply quotes the conversation.
/// </summary>
public sealed class CheckpointSummaryException(string failure, UsageMessage? usage = null)
    : InvalidOperationException($"The summary pass gave no usable summary: {failure}.")
{
    /// <summary>One of <see cref="CheckpointSummaryFailures" />.</summary>
    public string Failure { get; } = failure;

    /// <summary>What the call used, or null when the provider did not say.</summary>
    public UsageMessage? Usage { get; } = usage;

    /// <summary>Characters of visible reply text.</summary>
    public int ReplyChars { get; init; }

    /// <summary>Characters of readable thinking that came with the reply.</summary>
    public int ThinkingChars { get; init; }
}
