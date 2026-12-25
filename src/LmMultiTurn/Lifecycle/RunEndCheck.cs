using System.Collections.Immutable;
using System.Text;
using AchieveAi.LmDotnetTools.LmCore.Messages;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;

/// <summary>
/// A host's question to an agent that is about to end its run: asked of the model only, never shown to
/// a subscriber, and never saved unless the run goes on because of the answer.
/// </summary>
/// <remarks>
/// <para>
/// The loop asks when a turn ends with no tool call, after the run called at least one tool. A run that
/// only talked (an answer, a question to the user) is never asked. The request is the turn's usual
/// request with <see cref="RunEndCheckRequest.Prompt"/> appended to what is sent: the tools are
/// unchanged, so the provider's prompt cache still applies.
/// </para>
/// <para>
/// How the answer is read. No tool call: the exchange is dropped and the run ends. Tool calls that are
/// all in <see cref="RunEndCheckRequest.SilentToolNames"/>: they run, in order. If all of them succeed the
/// exchange is dropped and the run ends. If any is refused or fails, the prompt is saved with what became
/// of each call, and the run takes another turn, in view; a call that succeeded is not run again. Any
/// other tool call, one the provider ran itself (a web search) or one that parks the run (<c>Wait</c>)
/// included: the loop runs nothing of the answer, the prompt is saved and the run takes another turn, in
/// view. What is saved is a
/// <see cref="HostRunNotice"/>. A provider that reports no message for its own tools cannot be read this way.
/// </para>
/// </remarks>
public sealed record RunEndCheckOptions
{
    /// <summary>
    /// What to ask, or null for nothing to ask. Called on the loop's thread at each run end that
    /// qualifies; a throw is logged and reads as null.
    /// </summary>
    public required Func<RunEndCheckContext, RunEndCheckRequest?> Evaluate { get; init; }

    /// <summary>
    /// Told how the agent answered a check that was asked, on the loop's thread, before the run ends or
    /// goes on. For a host whose own bookkeeping must tell out-of-view tool calls from ones in view.
    /// A throw is logged. Not called when the check's model call failed.
    /// </summary>
    /// <remarks>
    /// Gets <see cref="RunEndCheckAnswer.BackToWork"/> in place of
    /// <see cref="RunEndCheckAnswer.SilentToolsRefused"/>: a host that knows only the first three answers
    /// must treat it as a run that goes on. Some of its silent calls may have taken effect;
    /// <see cref="AnsweredWithOutcome"/> tells the two apart and counts them.
    /// </remarks>
    public Action<RunEndCheckAnswer>? Answered { get; init; }

    /// <summary>
    /// As <see cref="Answered"/>, with the exact answer and how many silent calls took effect. A host may
    /// set either or both; <see cref="Answered"/> is called first.
    /// </summary>
    public Action<RunEndCheckOutcome>? AnsweredWithOutcome { get; init; }

    /// <summary>The most checks one run gets, so an agent that keeps stopping short cannot loop.</summary>
    public int MaxChecksPerRun { get; init; } = 2;
}

/// <summary>How an agent answered a run-end check. The numbers are fixed: a host may store them.</summary>
public enum RunEndCheckAnswer
{
    /// <summary>No tool call: the exchange was dropped and the run ends.</summary>
    NothingToChange = 0,

    /// <summary>
    /// Only <see cref="RunEndCheckRequest.SilentToolNames"/>: they all succeeded out of view and the run ends.
    /// </summary>
    SilentTools = 1,

    /// <summary>
    /// Another tool was called, or the provider ran one of its own: the loop ran nothing, the prompt was
    /// saved and the run takes another turn.
    /// </summary>
    BackToWork = 2,

    /// <summary>
    /// Only <see cref="RunEndCheckRequest.SilentToolNames"/>, and at least one was refused or failed: the
    /// prompt was saved with what became of each call and the run takes another turn. Only
    /// <see cref="RunEndCheckOptions.AnsweredWithOutcome"/> gets it.
    /// </summary>
    SilentToolsRefused = 3,
}

/// <summary>What came of a check that was asked.</summary>
/// <param name="Answer">How the agent answered.</param>
/// <param name="AppliedCalls">
/// The silent tool calls that succeeded out of view. Zero when every one was refused, and for an answer
/// that ran none.
/// </param>
public sealed record RunEndCheckOutcome(RunEndCheckAnswer Answer, int AppliedCalls);

/// <summary>The run a check is about.</summary>
/// <param name="ThreadId">The agent's thread.</param>
/// <param name="RunId">The run that is about to end.</param>
/// <param name="ChecksSoFar">Checks this run already had.</param>
public sealed record RunEndCheckContext(string ThreadId, string RunId, int ChecksSoFar);

/// <summary>One check: the text the model reads, and the tools it may answer with out of view.</summary>
public sealed record RunEndCheckRequest
{
    /// <summary>The text appended to the request.</summary>
    public required string Prompt { get; init; }

    /// <summary>
    /// Tools whose calls run without being saved or shown when they are all the answer holds. A host
    /// lists only tools whose effect it shows some other way (a task board's own panel, say).
    /// </summary>
    /// <remarks>
    /// Never list a tool that can return <c>ToolHandlerResult.Deferred</c>: nothing out of view can wait for
    /// its result. The loop keeps its own two, <c>Wait</c> and <c>AskUserQuestion</c>, from running out of view
    /// even if they are listed, also under a prefixed name (<c>TriggerTools-Wait</c>). It cannot know ahead of the call that a host's tool will defer: that one runs,
    /// is reported to the agent as refused, and whatever it started stays started.
    /// </remarks>
    public IReadOnlySet<string> SilentToolNames { get; init; } = ImmutableHashSet<string>.Empty;
}

/// <summary>
/// Builds and recognises a host's note to the model that no subscriber sees: a run-end check's prompt,
/// or a <see cref="MultiTurnAgentLoop.RunStartNote"/>.
/// </summary>
/// <remarks>
/// A <see cref="Role.User"/> text for the reasons <see cref="ElapsedTimeNotice"/> gives. The
/// <see cref="MetadataKey"/> marker survives persistence, so a host can keep the row out of what a
/// client reloads.
/// </remarks>
public static class HostRunNotice
{
    /// <summary>Metadata key that marks a <see cref="TextMessage"/> as a host's note.</summary>
    public const string MetadataKey = "host_run_notice";

    private const int MaxCallText = 200;
    private const int MaxReasonText = 400;

    /// <summary>True when <paramref name="message"/> is a host's note.</summary>
    public static bool IsNotice(IMessage message) =>
        message is TextMessage { Metadata: { } metadata } && metadata.ContainsKey(MetadataKey);

    /// <summary>The note as the model reads it, and as it is saved.</summary>
    public static TextMessage Build(string text) =>
        new()
        {
            Text = text,
            Role = Role.User,
            Metadata = ImmutableDictionary<string, object>.Empty.Add(MetadataKey, true),
        };

    /// <summary>
    /// The saved note of a check whose silent calls did not all succeed: the prompt, then each call with
    /// <c>applied</c> or why it was refused, so the agent repeats only what did not take effect. It also says
    /// that replies count again: the prompt may have told the agent that nobody reads its reply.
    /// </summary>
    internal static TextMessage BuildRefused(string prompt, IEnumerable<(ToolCallMessage Call, string? Refusal)> calls)
    {
        var text = new StringBuilder(prompt.TrimEnd()).Append(
            "\n\nYou answered this with the tool calls below. Do not repeat an applied one. "
                + "From here on you are in view again: your last reply is the run's answer."
        );
        foreach (var (call, refusal) in calls)
        {
            _ = text.Append("\n- ")
                .Append(call.FunctionName)
                .Append(' ')
                .Append(OneLine(call.FunctionArgs ?? "{}", MaxCallText))
                .Append(refusal is null ? ": applied" : ": refused: " + OneLine(refusal, MaxReasonText));
        }

        return Build(text.ToString());
    }

    private static string OneLine(string text, int cap)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        if (text.Length <= cap)
        {
            return text;
        }

        // Never half of a surrogate pair.
        return text[..(char.IsHighSurrogate(text[cap - 1]) ? cap - 1 : cap)] + "…";
    }
}
