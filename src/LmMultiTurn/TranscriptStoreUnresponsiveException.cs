namespace AchieveAi.LmDotnetTools.LmMultiTurn;

/// <summary>
/// Thrown by a send that an agent refuses because too many of its transcript rows are still waiting to be
/// saved: the conversation store has stopped answering (#1038).
/// </summary>
/// <remarks>
/// <para>
/// <b>This is retryable, once the store recovers.</b> Nothing was enqueued, recorded or announced. Every row
/// already accepted stays queued in order and is saved when the store answers again; no row is dropped. The
/// agent accepts input again by itself once those rows are all saved, so a caller retries the same send
/// rather than resolving a different agent.
/// </para>
/// <para>
/// Only new input through <c>SendAsync</c> and <c>TrySendAsync</c> is refused, before anything about it is
/// recorded or announced. The run in progress finishes, and the loop's own resumes of work it already
/// accepted still run. See <see cref="MultiTurnAgentBase.MaxUnsavedRows"/>.
/// </para>
/// </remarks>
public sealed class TranscriptStoreUnresponsiveException : InvalidOperationException
{
    /// <summary>The error code a host reports this refusal under.</summary>
    public const string ErrorCode = "transcript_store_unresponsive";

    /// <summary>Creates the exception for a refused send.</summary>
    /// <param name="threadId">The conversation the input was sent to.</param>
    /// <param name="unsavedRows">How many rows were still waiting to be saved when the send was refused.</param>
    /// <param name="limit">The limit those rows reached.</param>
    public TranscriptStoreUnresponsiveException(string threadId, int unsavedRows, int limit)
        : base(
            $"The conversation store has stopped saving thread '{threadId}': {unsavedRows} transcript rows are "
                + $"still waiting to be saved (limit {limit}). Nothing was queued and no saved row was lost; "
                + "retry once the store has caught up."
        )
    {
        ThreadId = threadId;
        UnsavedRows = unsavedRows;
        Limit = limit;
    }

    /// <summary>The conversation the refused input was sent to.</summary>
    public string ThreadId { get; }

    /// <summary>How many rows were still waiting to be saved when the send was refused.</summary>
    public int UnsavedRows { get; }

    /// <summary>The limit <see cref="UnsavedRows"/> reached.</summary>
    public int Limit { get; }
}
