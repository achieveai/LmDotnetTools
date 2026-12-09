namespace LmStreaming.Sample.Tests.TestDoubles;

/// <summary>
/// A pooled agent whose conversation store has stopped saving its transcript: both sends refuse with
/// <see cref="TranscriptStoreUnresponsiveException"/>, as <c>MultiTurnAgentBase</c> does at its unsaved-row
/// limit (#1038), until <see cref="Backlogged"/> is cleared.
/// </summary>
/// <remarks>
/// A switch rather than a real agent with a held store, for the reason <see cref="FakeMultiTurnAgent.RefuseAccepts"/>
/// is one: a host test needs the outcome, and the refusal itself is pinned where it lives, in
/// <c>LmMultiTurn.Tests.Persistence.UnsavedRowLimitTests</c>. The sends are re-implemented on the interface
/// because the base double's are not virtual.
/// </remarks>
internal sealed class BackloggedAgent(string threadId) : FakeMultiTurnAgent(threadId), IMultiTurnAgent
{
    public bool Backlogged { get; set; } = true;

    ValueTask<SendReceipt> IMultiTurnAgent.SendAsync(
        List<IMessage> messages,
        string? inputId,
        string? parentRunId,
        CancellationToken ct
    ) => Backlogged ? throw Refusal() : SendAsync(messages, inputId, parentRunId, ct);

    ValueTask<SendReceipt?> IMultiTurnAgent.TrySendAsync(
        List<IMessage> messages,
        string? inputId,
        string? parentRunId,
        CancellationToken ct
    ) => Backlogged ? throw Refusal() : TrySendAsync(messages, inputId, parentRunId, ct);

    private TranscriptStoreUnresponsiveException Refusal() => new(ThreadId, unsavedRows: 200, limit: 200);
}
