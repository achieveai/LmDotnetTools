using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.Collaboration;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using Microsoft.Extensions.Logging;

namespace AchieveAi.LmDotnetTools.LmWorkflow.Collaboration;

/// <summary>
///     The collaboration capability surface of one workflow controller: peers WRITE to it (an
///     <see cref="AgentMessage"/> is delivered into the controller loop's own non-blocking input path) and
///     permitted readers READ from it (the run's live status and the controller's persisted orchestration
///     transcript).
/// </summary>
/// <remarks>
///     <para>
///         <b>Why LmWorkflow owns this.</b> <c>LmMultiTurn</c>'s own loop endpoint is internal to that
///         assembly, and a workflow controller has to be registered BEFORE its loop exists (capacity is taken
///         first, so a refused run never builds a loop at all). The endpoint is therefore late-bound: until
///         <see cref="Attach"/> runs, a delivery is an explicit, recoverable refusal rather than a crash, and
///         <see cref="Detach"/> restores that state once the run is torn down.
///     </para>
///     <para>
///         <b>Authority.</b> Delivery only enqueues ordinary input on the controller loop. It cannot drive a
///         workflow transition: every transition still goes through the runtime's validated workflow tools,
///         which reject anything the current graph state does not already permit. Agent-authored content
///         therefore never grants approval nor expands the controller's authority.
///     </para>
/// </remarks>
internal sealed class WorkflowControllerEndpoint : IAgentWriteEndpoint, IAgentReadEndpoint
{
    /// <summary>Reason recorded when the controller's run is not (or no longer) live.</summary>
    internal const string NotRunningReasonCode = "not_running";

    /// <summary>Reason recorded when the controller loop's input channel is full.</summary>
    internal const string InputQueueFullReasonCode = "input_queue_full";

    private readonly Func<string> _status;
    private readonly string _threadId;
    private readonly IConversationStore? _conversationStore;
    private readonly ILogger? _logger;
    private IMultiTurnAgent? _loop;

    /// <summary>Creates the endpoint for one controller run.</summary>
    /// <param name="status">Reads the run's live collaboration status. Never blocks.</param>
    /// <param name="threadId">The controller loop's persistence thread id, read for the transcript.</param>
    /// <param name="conversationStore">
    ///     The store the controller's own turns are persisted to. When absent the transcript facet reports
    ///     empty rather than failing — the run is simply not persisted, so there is nothing to read.
    /// </param>
    /// <param name="logger">
    ///     Records what the transcript read had to drop: one line per unreadable row, plus a summary
    ///     naming the unreadable and unpaired counts whenever the returned list is shorter than the rows
    ///     loaded. The summary is what covers the unpaired half — the pairing sweep has no per-row
    ///     callback. Optional only because the endpoint is constructed on a path that does not always
    ///     have a logger; when it is absent the drops are silent, which is why the launcher threads its
    ///     own logger in.
    /// </param>
    internal WorkflowControllerEndpoint(
        Func<string> status,
        string threadId,
        IConversationStore? conversationStore,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentException.ThrowIfNullOrEmpty(threadId);

        _status = status;
        _threadId = threadId;
        _conversationStore = conversationStore;
        _logger = logger;
    }

    /// <summary>Binds the controller loop once it exists, making the write facet live.</summary>
    internal void Attach(IMultiTurnAgent loop)
    {
        ArgumentNullException.ThrowIfNull(loop);
        Volatile.Write(ref _loop, loop);
    }

    /// <summary>Unbinds the loop at teardown so a late delivery is refused instead of hitting a disposed loop.</summary>
    internal void Detach() => Volatile.Write(ref _loop, null);

    /// <inheritdoc />
    public async ValueTask<AgentDeliveryOutcome> DeliverAsync(
        AgentMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(message);

        if (Volatile.Read(ref _loop) is not { } loop)
        {
            return new AgentDeliveryOutcome(AgentDeliveryDisposition.Refused, NotRunningReasonCode);
        }

        // TrySendAsync (not the blocking send) so a full input channel is a visible, recoverable refusal
        // rather than a delivery task that stalls behind the controller's lifecycle.
        try
        {
            var receipt = await loop.TrySendAsync([message], ct: cancellationToken).ConfigureAwait(false);

            return receipt is null
                ? new AgentDeliveryOutcome(AgentDeliveryDisposition.Refused, InputQueueFullReasonCode)
                : new AgentDeliveryOutcome(AgentDeliveryDisposition.Delivered);
        }
        catch (TranscriptStoreUnresponsiveException)
        {
            // The loop refuses new input until its store catches up (#1038), which it does by itself: a
            // refusal to try again later, not a delivery that can never work.
            return new AgentDeliveryOutcome(
                AgentDeliveryDisposition.Refused,
                TranscriptStoreUnresponsiveException.ErrorCode
            );
        }
    }

    /// <inheritdoc />
    public ValueTask<string> GetStatusAsync(CancellationToken cancellationToken = default) => new(_status());

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<IMessage>> GetTranscriptAsync(CancellationToken cancellationToken = default)
    {
        if (_conversationStore is null)
        {
            return [];
        }

        var persisted = await _conversationStore.LoadMessagesAsync(_threadId, cancellationToken).ConfigureAwait(false);

        // Read PER-RECORD, not all-or-nothing (#498). The bulk converter throws on the first row that
        // will not deserialize, which made one bit-rotted row enough to render an entire conversation
        // transcript permanently unfetchable through this endpoint — the same defect already fixed for
        // MultiTurnAgentBase.RecoverAsync in #489/#495, of which this was the last unconverted call
        // site. The same call also drops any tool call or result left without its partner, which is not
        // optional here: the skip itself orphans partners (call and result are separate rows), a lost
        // append orphans them with no corruption at all, and a reader that returned the orphan would
        // hand its consumer a shape every provider rejects with a 400.
        //
        // The skip count is accumulated HERE rather than read back from the converter because it is one
        // term of the partition reported below: the callback fires exactly once per row the converter
        // could not read, so unreadableCount is that count by construction.
        var unreadableCount = 0;
        var transcript = MessagePersistenceConverter.FromPersistedMessagesResilient(
            persisted,
            onSkipped: (row, ex) =>
            {
                unreadableCount++;
                _logger?.LogWarning(
                    ex,
                    "Skipping unreadable persisted record {RecordId} while reading the workflow "
                        + "controller transcript for thread {ThreadId}",
                    row.Id,
                    _threadId
                );
            },
            cancellationToken: cancellationToken
        );

        // Report the DROPS, not only the survivors, and mirror the partition RecoverAsync already
        // reports (MultiTurnAgentBase.cs): restored + unreadable + unpaired == attempted, so nothing can
        // hide between the terms. The unpaired term is the one that would otherwise be invisible — the
        // pairing sweep has no per-row callback, and its likelier origin (a lost append, no corruption
        // anywhere) fires onSkipped zero times, so without this line the commoner of the two drop
        // routes is completely silent. Emitted only when something was actually dropped: a clean read
        // is the overwhelmingly normal case and does not deserve a line on every transcript fetch.
        var unpairedCount = persisted.Count - unreadableCount - transcript.Count;
        if (unreadableCount + unpairedCount > 0)
        {
            _logger?.LogWarning(
                "Read {MessageCount} of {AttemptedCount} persisted records for the workflow controller "
                    + "transcript on thread {ThreadId} ({UnreadableCount} unreadable, {UnpairedCount} "
                    + "unpaired tool messages dropped)",
                transcript.Count,
                persisted.Count,
                _threadId,
                unreadableCount,
                unpairedCount
            );
        }

        return transcript;
    }
}
