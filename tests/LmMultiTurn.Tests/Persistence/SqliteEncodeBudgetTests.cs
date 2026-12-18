using System.Collections;
using System.Data;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LmMultiTurn.Tests.Persistence;

/// <summary>
/// How <see cref="SqliteConversationStore"/> limits the work appends and replaces do before they take the write
/// connection: <see cref="SqliteEncodeBudget"/> bounds how many rows compress at once and how many compressed
/// bytes callers hold while the writer is busy, and a canceled append stops before it reads its batch.
/// </summary>
public class SqliteEncodeBudgetTests : IAsyncLifetime
{
    // Every wait on a held gate ends here, so a leaked slot or reservation fails the test instead of hanging it.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private string _databasePath = null!;

    public Task InitializeAsync()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"budget_{Guid.NewGuid():N}.db");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        SqliteTestPools.Clear(_databasePath);
        foreach (var path in new[] { _databasePath, _databasePath + "-wal", _databasePath + "-shm" })
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // A pooled handle can outlive the clear on some platforms; the temp file is harmless.
            }
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_reservation_waits_in_order_until_its_bytes_fit_and_one_over_the_budget_takes_all_of_it()
    {
        var budget = new SqliteEncodeBudget(maxEncoders: 1, maxRetainedBytes: 100);
        var sixty = await budget.ReserveAsync(60, default);
        var fifty = budget.ReserveAsync(50, default);
        var ten = budget.ReserveAsync(10, default);
        await Task.Delay(100);
        fifty.IsCompleted.Should().BeFalse("60 + 50 is over the budget");
        ten.IsCompleted.Should().BeFalse("reservations go in order, so small ones cannot starve a large one");

        sixty.Dispose();
        (await fifty.WaitAsync(Deadline)).Dispose();
        var tenHeld = await ten.WaitAsync(Deadline);
        budget.RetainedBytes.Should().Be(10);

        var all = budget.ReserveAsync(1_000, default);
        await Task.Delay(100);
        all.IsCompleted.Should().BeFalse("a request over the budget takes all of it, so it waits for the rest");
        tenHeld.Dispose();
        using (await all.WaitAsync(Deadline))
        {
            budget.RetainedBytes.Should().Be(100);
        }

        budget.RetainedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_canceled_wait_holds_nothing_and_lets_the_next_caller_in()
    {
        var budget = new SqliteEncodeBudget(maxEncoders: 1, maxRetainedBytes: 100);
        var held = await budget.ReserveAsync(100, default);
        using var cts = new CancellationTokenSource();
        var canceled = budget.ReserveAsync(1, cts.Token);

        await cts.CancelAsync();
        Func<Task> wait = () => canceled;
        await wait.Should().ThrowAsync<OperationCanceledException>();

        held.Dispose();
        using var next = await budget.ReserveAsync(100, default).WaitAsync(Deadline);
        budget.RetainedBytes.Should().Be(100);
    }

    [Fact]
    public async Task No_more_rows_compress_at_once_than_the_encoder_limit()
    {
        var budget = new SqliteEncodeBudget(maxEncoders: 2, maxRetainedBytes: 100);
        using var release = new ManualResetEventSlim();
        var entered = 0;
        List<Task<int>> encodes;
        try
        {
            encodes =
            [
                .. Enumerable
                    .Range(0, 3)
                    .Select(_ =>
                        Task.Run(() =>
                            budget.EncodeAsync(
                                () =>
                                {
                                    _ = Interlocked.Increment(ref entered);
                                    release.Wait();
                                    return 0;
                                },
                                default
                            )
                        )
                    ),
            ];

            await WaitUntilAsync(() => Volatile.Read(ref entered) == 2);
            await Task.Delay(100);
            Volatile.Read(ref entered).Should().Be(2, "the third waits for a slot");
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(encodes).WaitAsync(Deadline);
        entered.Should().Be(3);
    }

    [Fact]
    public async Task Appends_behind_a_held_writer_stop_compressing_once_their_blobs_fill_the_budget()
    {
        var json = TextJson(new string('x', 100_000));
        var bound = SqliteMessageJson.EncodedBound(json);
        var factory = new WatchedFactory(_databasePath);
        await using var store = new SqliteConversationStore(factory, ownsFactory: true)
        {
            EncodeBudget = new(maxEncoders: 1, maxRetainedBytes: (2 * bound) + (bound / 2)),
        };
        // Creates the schema before the writer is held.
        await store.AppendMessagesAsync("warm-up", [Row("warm-up", "w", TextJson("small"))]);

        factory.Hold();
        List<Task> appends;
        try
        {
            appends =
            [
                .. Enumerable
                    .Range(0, 4)
                    .Select(i => store.AppendMessagesAsync($"t{i}", [Row($"t{i}", $"m{i}", json)])),
            ];
            await WaitUntilAsync(() => factory.Arrived >= 2);
            await Task.Delay(200);
            factory.Arrived.Should().Be(2, "a third blob would not fit, so that caller waits before compressing");
            store.EncodeBudget.RetainedBytes.Should().Be(2 * bound, "the first two hold their room until they write");
        }
        finally
        {
            factory.Resume();
        }

        await Task.WhenAll(appends).WaitAsync(Deadline);
        store.EncodeBudget.RetainedBytes.Should().Be(0);
        (await store.LoadMessagesAsync("t3")).Single().MessageJson.Should().Be(json);
    }

    [Fact]
    public async Task A_write_that_compresses_waits_for_room_in_the_budget_but_one_that_stays_text_does_not()
    {
        await using var store = new SqliteConversationStore(_databasePath)
        {
            EncodeBudget = new(maxEncoders: 1, maxRetainedBytes: 1024 * 1024),
        };
        await store.AppendMessagesAsync(
            "t",
            [Row("t", "big", TextJson("small"), 1), Row("t", "small", TextJson("a"), 2)]
        );
        var bigJson = TextJson(new string('y', 10_000));

        var full = await store.EncodeBudget.ReserveAsync(1024 * 1024, default);
        Task big;
        try
        {
            big = store.ReplaceMessageAsync("t", Row("t", "big", bigJson, 1));
            await store.ReplaceMessageAsync("t", Row("t", "small", TextJson("b"), 2)).WaitAsync(Deadline);
            await store.AppendMessagesAsync("t", [Row("t", "tiny", TextJson("c"), 3)]).WaitAsync(Deadline);
            await Task.Delay(100);
            big.IsCompleted.Should().BeFalse("its blob has no room until the budget frees");
        }
        finally
        {
            full.Dispose();
        }

        await big.WaitAsync(Deadline);
        (await store.LoadMessagesAsync("t"))
            .Select(m => m.MessageJson)
            .Should()
            .Equal(bigJson, TextJson("b"), TextJson("c"));
    }

    [Fact]
    public async Task A_batch_bigger_than_the_budget_compresses_only_the_rows_that_fit_and_keeps_the_rest_as_text()
    {
        // Room for two and a half rows: an append of four compresses two, and a replacement whose worst case
        // alone is over the budget stays TEXT. So no caller holds more compressed bytes than the budget.
        var json = TextJson(new string('x', 100_000));
        var bound = SqliteMessageJson.EncodedBound(json);
        await using var store = new SqliteConversationStore(_databasePath)
        {
            EncodeBudget = new(maxEncoders: 1, maxRetainedBytes: (2 * bound) + (bound / 2)),
        };

        await store
            .AppendMessagesAsync("t", [.. Enumerable.Range(0, 4).Select(i => Row("t", $"m{i}", json, i))])
            .WaitAsync(Deadline);
        store.EncodeBudget.RetainedBytes.Should().Be(0);
        (await StorageClassesAsync("t")).Should().Equal("blob", "blob", "text", "text");

        var huge = TextJson(new string('y', 300_000));
        await store.ReplaceMessageAsync("t", Row("t", "m1", huge, 1)).WaitAsync(Deadline);
        (await StorageClassesAsync("t")).Should().Equal("blob", "text", "text", "text");

        store.EncodeBudget.RetainedBytes.Should().Be(0);
        (await store.LoadMessagesAsync("t")).Select(m => m.MessageJson).Should().Equal(json, huge, json, json);
    }

    [Fact]
    public async Task An_append_canceled_after_its_metadata_read_never_reads_its_batch()
    {
        // The last await before the batch is sorted is the fork-point metadata read, so the token is canceled
        // when that read's connection closes.
        var factory = new WatchedFactory(_databasePath);
        await using var store = new SqliteConversationStore(factory, ownsFactory: true);
        await store.AppendMessagesAsync("warm-up", [Row("warm-up", "w", TextJson("small"))]);
        using var cts = new CancellationTokenSource();
        factory.AfterReadClosed = cts.Cancel;
        var batch = new WatchedBatch([Row("t", "m", TextJson(new string('z', 2_000)))]);

        var append = () => store.AppendMessagesAsync("t", batch, cts.Token);

        await append.Should().ThrowAsync<OperationCanceledException>();
        factory.ReadsClosed.Should().Be(1, "the token was canceled after the metadata read, not before it");
        batch.Reads.Should().Be(0, "a canceled append neither sorts nor compresses its batch");
    }

    private async Task<List<string>> StorageClassesAsync(string threadId)
    {
        await using var connection = new SqliteConnection($"Data Source={_databasePath};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT typeof(message_json) FROM messages WHERE thread_id = $thread_id ORDER BY seq;";
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        using var reader = await command.ExecuteReaderAsync();
        var classes = new List<string>();
        while (await reader.ReadAsync())
        {
            classes.Add(reader.GetString(0));
        }

        return classes;
    }

    private static string TextJson(string text) => $$"""{"$type":"text","text":"{{text}}","role":"user"}""";

    private static PersistedMessage Row(string threadId, string id, string json, long timestamp = 100) =>
        ConversationStoreHarness.Row(threadId, id, timestamp, messageJson: json);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should hold within 5 seconds");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Holds every write connection after <see cref="Hold"/> until <see cref="Resume"/>, counting the callers, and
    /// runs <see cref="AfterReadClosed"/> each time a read connection closes.
    /// </summary>
    private sealed class WatchedFactory(string databasePath) : ISqliteConnectionFactory
    {
        private readonly SqliteConnectionFactory _inner = new(databasePath);
        private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _open = Task.CompletedTask;
        private int _arrived;
        private int _readsClosed;

        public int Arrived => Volatile.Read(ref _arrived);

        public int ReadsClosed => Volatile.Read(ref _readsClosed);

        public Action? AfterReadClosed { get; set; }

        public void Hold()
        {
            _arrived = 0;
            _open = _resumed.Task;
        }

        public void Resume() => _resumed.TrySetResult();

        public async Task<SqliteConnection> GetConnectionAsync(CancellationToken ct = default)
        {
            var connection = await _inner.GetConnectionAsync(ct);
            if (AfterReadClosed is { } after)
            {
                connection.StateChange += (_, e) =>
                {
                    if (e.CurrentState == ConnectionState.Closed)
                    {
                        _ = Interlocked.Increment(ref _readsClosed);
                        after();
                    }
                };
            }

            return connection;
        }

        public async Task<SqliteConnection> GetWriteConnectionAsync(CancellationToken ct = default)
        {
            _ = Interlocked.Increment(ref _arrived);
            await _open.WaitAsync(ct);
            return await _inner.GetWriteConnectionAsync(ct);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    /// <summary>A batch that counts how often the store reads its rows; only its count is free.</summary>
    private sealed class WatchedBatch(IReadOnlyList<PersistedMessage> rows) : IReadOnlyList<PersistedMessage>
    {
        public int Reads { get; private set; }

        public int Count => rows.Count;

        public PersistedMessage this[int index]
        {
            get
            {
                Reads++;
                return rows[index];
            }
        }

        public IEnumerator<PersistedMessage> GetEnumerator()
        {
            Reads++;
            return rows.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
