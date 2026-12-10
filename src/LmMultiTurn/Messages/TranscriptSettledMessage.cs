using System.Collections.Immutable;
using System.Text.Json.Serialization;
using AchieveAi.LmDotnetTools.LmCore.Messages;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Messages;

/// <summary>
/// Live-only notice that the row saves a run's completion stopped waiting for have now finished, so a reader
/// that loaded the stored transcript since that completion should load it again (#1033).
/// </summary>
/// <remarks>
/// <para>
/// Run completion waits for issued row saves for a bounded time only (<c>IssuedSavesWaitBudget</c>). Past it,
/// <see cref="RunCompletedMessage"/> is published while a save is still on its way, and a reader that takes its
/// snapshot on that completion can miss the row. A store append publishes nothing, so this is the one notice
/// that the row has landed. It is published once per wait that ran out, when the saves it waited on finish,
/// failed ones included, and no row is left waiting to be saved: a compaction saver keeps a row the store refused
/// queued, so that row is announced once it is saved, not when it is refused. A reader that loads again then finds
/// whatever the store holds.
/// </para>
/// <para>
/// Carries only the thread id. It is transient (<see cref="ITransientMessage"/>): never buffered, added to
/// history or persisted, because a reader that connects later loads the stored transcript anyway. WebSocket
/// discriminator: <c>transcript_settled</c>.
/// </para>
/// </remarks>
public sealed record TranscriptSettledMessage([property: JsonPropertyName("threadId")] string? ThreadId)
    : IMessage,
        ITransientMessage
{
    // IMessage-only members, not part of the wire contract: JsonIgnore keeps them out whatever options serialize it.
    [JsonIgnore]
    public Role Role => Role.System;

    [JsonIgnore]
    public string? FromAgent { get; init; }

    [JsonIgnore]
    public string? GenerationId { get; init; }

    [JsonIgnore]
    public ImmutableDictionary<string, object>? Metadata { get; init; }
}
