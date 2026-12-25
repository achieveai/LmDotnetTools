using System.Collections.Immutable;
using AchieveAi.LmDotnetTools.LmCore.Messages;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;

/// <summary>
/// A host's question to an agent that is about to end its run: asked of the model only, never shown to
/// a subscriber, and never saved unless the agent answers by going back to work.
/// </summary>
/// <remarks>
/// <para>
/// The loop asks when a turn ends with no tool call, after the run called at least one tool. A run that
/// only talked (an answer, a question to the user) is never asked. The request is the turn's usual
/// request with <see cref="RunEndCheckRequest.Prompt"/> appended to what is sent: the tools are
/// unchanged, so the provider's prompt cache still applies.
/// </para>
/// <para>
/// How the answer is read. Tool calls that are all in <see cref="RunEndCheckRequest.SilentToolNames"/>:
/// they run, the exchange is dropped and the run ends. No tool call: the exchange is dropped and the
/// run ends. Any other tool call: nothing of the answer runs, the prompt is saved as a
/// <see cref="HostRunNotice"/> and the run takes another turn, in view.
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
    public Action<RunEndCheckAnswer>? Answered { get; init; }

    /// <summary>The most checks one run gets, so an agent that keeps stopping short cannot loop.</summary>
    public int MaxChecksPerRun { get; init; } = 2;
}

/// <summary>How an agent answered a run-end check.</summary>
public enum RunEndCheckAnswer
{
    /// <summary>No tool call: the exchange was dropped and the run ends.</summary>
    NothingToChange,

    /// <summary>Only <see cref="RunEndCheckRequest.SilentToolNames"/>: they ran out of view and the run ends.</summary>
    SilentTools,

    /// <summary>Another tool was called: nothing ran, the prompt was saved and the run takes another turn.</summary>
    BackToWork,
}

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
}
