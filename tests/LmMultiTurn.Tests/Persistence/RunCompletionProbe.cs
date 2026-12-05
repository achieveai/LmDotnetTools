using System.Collections.Concurrent;
using System.Diagnostics;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;

namespace LmMultiTurn.Tests.Persistence;

/// <summary>Shared pieces of the tests that hold a row save open across a run's completion.</summary>
internal static class SaveWait
{
    /// <summary>
    /// What a loop logs when its wait for row saves runs out of budget. A skipped wait logs
    /// <see cref="NotWaitingAgain"/> instead, so each count tells the two apart.
    /// </summary>
    public const string Unfinished = "goes ahead with message saves still unfinished";

    /// <summary>What a loop logs when it skips the wait because an earlier one already ran out.</summary>
    public const string NotWaitingAgain = "goes ahead without waiting";

    /// <summary>Sends one input and returns the completion it ended with.</summary>
    public static async Task<RunCompletedMessage> RunAsync(MultiTurnAgentBase loop, string text, CancellationToken ct)
    {
        RunCompletedMessage? completed = null;
        await foreach (
            var message in loop.ExecuteRunAsync(new UserInput([new TextMessage { Text = text, Role = Role.User }]), ct)
        )
        {
            if (message is RunCompletedMessage done)
            {
                completed = done;
            }
        }

        return completed ?? throw new InvalidOperationException("the run never completed");
    }

    /// <summary>The thread's stored text rows, in store order.</summary>
    public static async Task<IReadOnlyList<string>> StoredTextsAsync(
        IConversationStore store,
        string threadId,
        CancellationToken ct = default
    ) =>
        [
            .. MessagePersistenceConverter
                .FromPersistedMessagesResilient(await store.LoadMessagesAsync(threadId, ct))
                .OfType<TextMessage>()
                .Select(m => m.Text),
        ];

    /// <summary>The stored texts once there are <paramref name="count"/> of them, or whatever there is after 5 s.</summary>
    public static async Task<IReadOnlyList<string>> StoredTextsEventuallyAsync(
        IConversationStore store,
        string threadId,
        int count,
        CancellationToken ct = default
    )
    {
        var texts = await StoredTextsAsync(store, threadId, ct);
        for (var i = 0; i < 100 && texts.Count < count; i++)
        {
            await Task.Delay(50, ct);
            texts = await StoredTextsAsync(store, threadId, ct);
        }

        return texts;
    }
}

/// <summary>
/// Watches run completion from inside the loop: when it starts waiting for issued row saves, and the moment
/// before each completion is published, with the time since that wait began and what the observer
/// read then. Observing there, not in a reader of the stream, means a reader that
/// runs late cannot hide an early publish.
/// </summary>
internal sealed class RunCompletionProbe<T>
{
    private readonly Stopwatch _sinceWait = new();
    private readonly ConcurrentQueue<Publication> _published = new();
    private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RunCompletionProbe(MultiTurnAgentBase loop, Func<RunCompletedMessage, Task<T>> observe)
    {
        loop.WaitingForIssuedSavesForTest = () =>
        {
            _sinceWait.Restart();
            _ = _waiting.TrySetResult();
        };
        loop.PublishingRunCompletionForTest = async completed =>
        {
            var elapsed = _sinceWait.Elapsed;
            _published.Enqueue(new Publication(completed, elapsed, await observe(completed)));
        };
    }

    /// <summary>Completes when a run's completion first starts waiting for its row saves.</summary>
    public Task Waiting => _waiting.Task;

    /// <summary>Every completion published so far, in order.</summary>
    public IReadOnlyList<Publication> Published => [.. _published];

    /// <summary>A published completion, how long after its save wait began, and what was observed then.</summary>
    public sealed record Publication(RunCompletedMessage Completed, TimeSpan SinceWait, T Observed);
}
