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
/// bytes callers hold while the writer is busy, and a canceled append stops before it reads its batch, or at the
/// next row once a row has compressed.
/// </summary>
public class SqliteEncodeBudgetTests : IAsyncLifetime
{
    // Every wait on a held gate, and every store's disposal (Teardown), ends here, so a leaked slot, reservation or
    // connection permit fails the test instead of hanging it.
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
        using var release = new ManualResetEventSlim();
        var entered = 0;
        var budget = new SqliteEncodeBudget(
            maxEncoders: 2,
            maxRetainedBytes: 100,
            encode: json =>
            {
                _ = Interlocked.Increment(ref entered);
                release.Wait();
                return json;
            }
        );
        List<Task<object>> encodes;
        try
        {
            // An encode holds its thread until release, so each starts on a dedicated (LongRunning) thread. On the
            // pool, a busy test run can queue them behind other work for longer than the deadline.
            encodes =
            [
                .. Enumerable
                    .Range(0, 3)
                    .Select(_ =>
                        Task.Factory.StartNew(
                                () => budget.EncodeAsync("row", default),
                                CancellationToken.None,
                                TaskCreationOptions.LongRunning,
                                TaskScheduler.Default
                            )
                            .Unwrap()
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
        var store = new SqliteConversationStore(factory, ownsFactory: true)
        {
            EncodeBudget = new(maxEncoders: 1, maxRetainedBytes: (2 * bound) + (bound / 2)),
        };
        await using var teardown = new Teardown(store);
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
        var store = new SqliteConversationStore(_databasePath)
        {
            EncodeBudget = new(maxEncoders: 1, maxRetainedBytes: 1024 * 1024),
        };
        await using var teardown = new Teardown(store);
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
        var store = new SqliteConversationStore(_databasePath)
        {
            EncodeBudget = new(maxEncoders: 1, maxRetainedBytes: (2 * bound) + (bound / 2)),
        };
        await using var teardown = new Teardown(store);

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
        var store = new SqliteConversationStore(factory, ownsFactory: true);
        await using var teardown = new Teardown(store);
        await store.AppendMessagesAsync("warm-up", [Row("warm-up", "w", TextJson("small"))]);
        using var cts = new CancellationTokenSource();
        factory.AfterReadClosed = cts.Cancel;
        var batch = new WatchedBatch([Row("t", "m", TextJson(new string('z', 2_000)))]);

        var append = () => store.AppendMessagesAsync("t", batch, cts.Token);

        await append.Should().ThrowAsync<OperationCanceledException>();
        factory.ReadsClosed.Should().Be(1, "the token was canceled after the metadata read, not before it");
        batch.Reads.Should().Be(0, "a canceled append neither sorts nor compresses its batch");
    }

    [Fact]
    public async Task An_append_canceled_while_a_row_compresses_stops_at_the_next_row_and_never_asks_for_the_writer()
    {
        // Room for one row of three: the first compresses and the other two would be written as TEXT, which has no
        // wait of its own. The token is canceled while that first row compresses.
        var json = TextJson(new string('x', 100_000));
        var bound = SqliteMessageJson.EncodedBound(json);
        using var cts = new CancellationTokenSource();
        var encoded = 0;
        var factory = new WatchedFactory(_databasePath);
        var store = new SqliteConversationStore(factory, ownsFactory: true)
        {
            EncodeBudget = new(
                maxEncoders: 1,
                maxRetainedBytes: bound,
                encode: row =>
                {
                    encoded++;
                    cts.Cancel();
                    return SqliteMessageJson.Encode(row);
                }
            ),
        };
        await using var teardown = new Teardown(store);
        await store.AppendMessagesAsync("warm-up", [Row("warm-up", "w", TextJson("small"))]);
        var arrived = factory.Arrived;

        var append = () =>
            store
                .AppendMessagesAsync(
                    "t",
                    [Row("t", "m0", json, 0), Row("t", "m1", json, 1), Row("t", "m2", json, 2)],
                    cts.Token
                )
                .WaitAsync(Deadline);

        await append.Should().ThrowAsync<OperationCanceledException>();
        encoded.Should().Be(1);
        factory
            .Arrived.Should()
            .Be(arrived, "the append stops at the next row, before it asks for the write connection");
        store.EncodeBudget.RetainedBytes.Should().Be(0, "a canceled append gives its reservation back");
        (await store.LoadMessagesAsync("t")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_teardown_whose_write_connection_never_comes_back_fails_at_its_deadline_instead_of_hanging()
    {
        // A store that owns its factory waits, when disposed, for every connection permit to come back. One that some
        // code leaks would hang an `await using` for good; the Teardown every test here uses gives up instead.
        var factory = new WatchedFactory(_databasePath);
        var store = new SqliteConversationStore(factory, ownsFactory: true);
        await store.AppendMessagesAsync("t", [Row("t", "m", TextJson("small"))]).WaitAsync(Deadline);
        var leaked = await factory.GetWriteConnectionAsync().WaitAsync(Deadline);
        try
        {
            var teardown = async () => await new Teardown(store, TimeSpan.FromMilliseconds(200)).DisposeAsync();

            await teardown.Should().ThrowWithinAsync<TimeoutException>(Deadline);
        }
        finally
        {
            await leaked.DisposeAsync();
        }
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
    /// Disposes a store within <see cref="Deadline"/> (or the deadline given). Disposing a store that owns its factory
    /// waits for every connection permit to come back, so without this a leaked one would hang the test's teardown.
    /// </summary>
    private sealed class Teardown(SqliteConversationStore store, TimeSpan? deadline = null) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await store.DisposeAsync().AsTask().WaitAsync(deadline ?? Deadline);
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
