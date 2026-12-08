namespace AchieveAi.LmDotnetTools.LmAgentInfra.Agents;

/// <summary>
/// Thrown when an agent would be built for a thread whose admission is held: a conversation delete is under way (see
/// <see cref="MultiTurnAgentPool.TryHoldAdmissionWhileNotPooled"/>). Nothing was built.
/// </summary>
/// <remarks>
/// Derives from <see cref="InvalidOperationException"/>, as the pool's other refusals do, so a caller that catches the
/// base type keeps working. A caller answers it as a conflict: a retry after the delete finds the conversation gone,
/// or, when the delete was abandoned, finds it open again.
/// </remarks>
public sealed class ConversationAdmissionClosedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="threadId">The thread whose admission is held.</param>
    public ConversationAdmissionClosedException(string threadId)
        : base($"Conversation '{threadId}' is being deleted; no agent can be built for it.")
    {
        ThreadId = threadId;
    }

    /// <summary>The thread whose admission is held.</summary>
    public string ThreadId { get; }
}
