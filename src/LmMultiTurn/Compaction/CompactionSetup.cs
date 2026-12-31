using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Messages;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Compaction;

/// <summary>
/// Everything a <see cref="MultiTurnAgentLoop"/> needs to run the just-in-time compaction policy (spec
/// 679 §5), handed to the loop's tool-control constructor. Null on the loop means the feature is
/// absent: the request is built exactly as before and no recall tool is registered. A hierarchy shares
/// one setup through <see cref="SubAgents.SubAgentOptions.Compaction"/>; every loop builds its own
/// summarizer over its own provider unless <see cref="Summarizer"/> is supplied.
/// </summary>
public sealed record CompactionSetup
{
    /// <summary>Policy flags and thresholds.</summary>
    public CompactionOptions Options { get; init; } = new();

    /// <summary>
    ///     The summary pass. Null builds a <see cref="ProviderCheckpointSummarizer"/> over the loop's own
    ///     provider agent with <see cref="CompactionOptions.SummaryModelId"/> (or the loop's model).
    /// </summary>
    public ICheckpointSummarizer? Summarizer { get; init; }

    /// <summary>
    ///     Replaces the built-in summarizer's system prompt; null keeps it. The host resolves it from
    ///     <see cref="CompactionOptions.SummaryPromptPath"/>, so the library does no file IO. Ignored when
    ///     <see cref="Summarizer"/> is supplied.
    /// </summary>
    public string? SummarySystemPrompt { get; init; }

    /// <summary>
    ///     Changes the options a built-in summarizer sends its call with; null sends them as they are. A host uses it to
    ///     ask for little thinking: how that is said differs per provider, and thinking counts toward
    ///     <see cref="CompactionOptions.SummaryMaxOutputTokens" />, so a model left at its default can use up the whole
    ///     answer before it writes a word of it. <see cref="GenerateReplyOptions.ModelId" /> names the model the call goes
    ///     to. The model, <see cref="GenerateReplyOptions.MaxToken" /> and the tools (<see cref="GenerateReplyOptions.Functions" />,
    ///     <see cref="GenerateReplyOptions.BuiltInTools" />, <see cref="GenerateReplyOptions.ToolChoice" />) stay as
    ///     <see cref="CompactionOptions" /> and the loop set them: a change to them is ignored, and the tools are not in
    ///     what the hook gets. With
    ///     <see cref="SummaryPrefixMode.CachedPrefix" />, a change the provider's prompt cache depends on costs the cached
    ///     prefix. Ignored when <see cref="Summarizer"/> is supplied.
    /// </summary>
    public Func<GenerateReplyOptions, GenerateReplyOptions>? ShapeSummaryOptions { get; init; }

    /// <summary>
    ///     Context window in tokens for a model id, or null when unknown (§5.3 row 2). The capacity
    ///     resolver of #681 adapts into this delegate; a host without one leaves it null and the policy
    ///     answers <c>capacity_unknown</c>.
    /// </summary>
    public Func<string?, long?>? ResolveWindowTokens { get; init; }

    /// <summary>
    ///     Counts the tokens of a run of text for the request estimate, the cut rules and the checkpoint
    ///     caps; null keeps the length / 4 heuristic. The host resolves it from
    ///     <see cref="CompactionOptions.TextTokenizer"/> (a real tokenizer), so the library takes no
    ///     tokenizer dependency.
    /// </summary>
    public Func<string?, long>? TextTokens { get; init; }

    /// <summary>Provider id used with the model id to look up <see cref="CompactionOptions.ModeByRoute"/>.</summary>
    public string? ProviderId { get; init; }

    /// <summary>
    ///     Decides whether a provider failure is a context-window overflow (the reactive path). Null uses
    ///     the built-in verdict: the provider said so (a 413, or an overflow error body such as "prompt is too
    ///     long" or <c>context_length_exceeded</c> anywhere in the exception chain), whatever the estimate. A
    ///     transport abort never qualifies (spec Q1).
    /// </summary>
    public Func<Exception, bool>? IsContextOverflow { get; init; }

    /// <summary>Clock for cache temperature, cooldown timestamps and checkpoint times.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>Environment reader for the kill switch variable; null reads the process environment.</summary>
    public Func<string, string?>? ReadEnvironment { get; init; }

    /// <summary>
    ///     Called once each time a checkpoint ACTIVATES on any loop that shares this setup (the root and every
    ///     descendant), after the applied status is published and before the next request is built; never for a
    ///     shadow, skipped or failed attempt. Return true when the hook changed the tools this loop sends: the
    ///     loop then re-estimates its tool-definition tokens from the registry, so the next request's estimate
    ///     includes them. Null (the default) changes nothing. An exception is logged and swallowed: the
    ///     checkpoint stays applied and the run continues. It is called for a run that is being stopped too, with a
    ///     token that is never cancelled, so a hook that can take long needs a time limit of its own.
    /// </summary>
    public Func<CheckpointActivation, CancellationToken, ValueTask<bool>>? OnCheckpointActivated { get; init; }
}

/// <summary>What <see cref="CompactionSetup.OnCheckpointActivated" /> is told about one activated checkpoint.</summary>
/// <param name="ThreadId">The compacting loop's own thread; route by this, not by <paramref name="AgentId" />.</param>
/// <param name="AgentId">The id the checkpoint is stamped with (<c>root</c> or <c>agent-N</c>).</param>
/// <param name="CheckpointId">The activated checkpoint.</param>
/// <param name="CheckpointSeq">The store sequence number of the activated checkpoint row.</param>
/// <param name="LastMessageSeq">
///     The highest sequence number among the thread's non-checkpoint rows when the checkpoint was cut (0 when none).
///     A consumer that keeps its own watermark knows no row arrived since then when this is not above it.
/// </param>
/// <param name="ToolCalls">
///     Every tool call in the thread's non-checkpoint rows, each with its row's sequence number, in sequence order.
///     A consumer counts the calls past its own watermark.
/// </param>
public sealed record CheckpointActivation(
    string ThreadId,
    string AgentId,
    string CheckpointId,
    long CheckpointSeq,
    long LastMessageSeq,
    IReadOnlyList<(long Seq, ToolCall Call)> ToolCalls
);

/// <summary>
/// Raised when the harness would otherwise send a request it knows exceeds the usable window: after the
/// reactive compaction and its one retry both overflowed, or when a pre-emptive compaction failed and
/// the request is still beyond <c>window − reserve</c> (spec 679 §5.6, #678 AC 7). The run completes with
/// <c>isError</c> and the message starts with <see cref="Reason"/>.
/// </summary>
public sealed class ContextOverflowException(string reason, string message, Exception? inner = null)
    : InvalidOperationException($"{reason}: {message}", inner)
{
    /// <summary>The typed reason, normally <see cref="CompactionFailureReasons.OverflowAfterCompaction"/>.</summary>
    public string Reason { get; } = reason;
}
