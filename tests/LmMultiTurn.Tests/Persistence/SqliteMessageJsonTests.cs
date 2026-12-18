using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LmMultiTurn.Tests.Persistence;

/// <summary>
/// How <see cref="SqliteConversationStore"/> stores <c>message_json</c>: large rows as tagged zstd BLOBs,
/// small rows and every row an older build wrote as TEXT, all read back exactly as written. A damaged row
/// loads as unreadable without hiding the rest of its conversation.
/// </summary>
public class SqliteMessageJsonTests : IAsyncLifetime
{
    private const string ThreadId = "thread-1";

    private static readonly string GoodLarge = TextJson(new string('g', 2000));
    private static readonly string GoodSmall = TextJson("good two");

    private string _databasePath = null!;
    private SqliteConversationStore _store = null!;

    public Task InitializeAsync()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid():N}.db");
        _store = new SqliteConversationStore(_databasePath);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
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
    }

    [Fact]
    public async Task Large_message_is_stored_as_a_tagged_blob_and_loads_exactly()
    {
        // Non-ASCII text, an emoji (a surrogate pair) and JSON escapes, repeated past the threshold.
        var json = Json(string.Concat(Enumerable.Repeat("café ✓ 🚀 \\\"quoted\\\" \\u002B line\\n ", 40)));

        await _store.AppendMessagesAsync(ThreadId, [Message("m1", json)]);

        var (type, bytes) = await RawAsync("m1");
        type.Should().Be("blob");
        bytes[0].Should().Be(SqliteMessageJson.ZstdTag);
        bytes.Length.Should().BeLessThan(Encoding.UTF8.GetByteCount(json));
        (await _store.LoadMessagesAsync(ThreadId)).Single().MessageJson.Should().Be(json);
        (await _store.LoadMessageRangeAsync(ThreadId, 1, 1, 10)).Single().MessageJson.Should().Be(json);
    }

    [Fact]
    public async Task Threshold_is_counted_in_utf8_bytes()
    {
        // "é" is two UTF-8 bytes, so both rows are about 260 chars but 511 and 512 bytes.
        var below = Json(new string('é', 250)); // 11 bytes of wrapper + 500
        var at = Json(new string('é', 250) + "x");
        Encoding.UTF8.GetByteCount(below).Should().Be(SqliteMessageJson.MinCompressedBytes - 1);
        Encoding.UTF8.GetByteCount(at).Should().Be(SqliteMessageJson.MinCompressedBytes);

        await _store.AppendMessagesAsync(ThreadId, [Message("below", below), Message("at", at, timestamp: 2)]);

        (await RawAsync("below")).Type.Should().Be("text");
        (await RawAsync("at")).Type.Should().Be("blob");
        (await _store.LoadMessagesAsync(ThreadId)).Select(m => m.MessageJson).Should().Equal(below, at);
    }

    [Fact]
    public async Task Text_rows_from_older_builds_load_alongside_new_compressed_rows()
    {
        var old = Json(new string('a', 2000));
        var fresh = Json(new string('b', 2000));
        _ = await _store.LoadMessagesAsync(ThreadId); // creates the schema
        await using (var connection = await OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO messages (id, thread_id, run_id, timestamp, message_type, role, message_json, seq)
                VALUES ('old', $thread_id, 'run-1', 1, 'TextMessage', 'User', $json, 1);
                """;
            command.Parameters.AddWithValue("$thread_id", ThreadId);
            command.Parameters.AddWithValue("$json", old);
            await command.ExecuteNonQueryAsync();
        }

        await _store.AppendMessagesAsync(ThreadId, [Message("new", fresh, timestamp: 2)]);

        (await RawAsync("old")).Type.Should().Be("text");
        (await RawAsync("new")).Type.Should().Be("blob");
        (await _store.LoadMessagesAsync(ThreadId)).Select(m => m.MessageJson).Should().Equal(old, fresh);
    }

    [Fact]
    public async Task Replace_stores_the_replacement_in_its_own_form()
    {
        var small = Json("small");
        var large = Json(new string('z', 4000));
        await _store.AppendMessagesAsync(ThreadId, [Message("grows", small), Message("shrinks", large, timestamp: 2)]);

        await _store.ReplaceMessageAsync(ThreadId, Message("grows", large));
        await _store.ReplaceMessageAsync(ThreadId, Message("shrinks", small, timestamp: 2));

        (await RawAsync("grows")).Type.Should().Be("blob");
        (await RawAsync("shrinks")).Type.Should().Be("text");
        (await _store.LoadMessagesAsync(ThreadId)).Select(m => m.MessageJson).Should().Equal(large, small);
    }

    [Fact]
    public async Task A_row_that_shrinks_far_past_the_first_buffer_guess_still_loads_exactly()
    {
        // Two million bytes of one repeated phrase shrink so far that the decode's first guess (16x the
        // frame plus 64 KiB) is too small, and the buffer has to grow to fit.
        var json = Json(string.Concat(Enumerable.Repeat("the same tool output line ", 80_000)));

        await _store.AppendMessagesAsync(ThreadId, [Message("m1", json)]);

        var (_, bytes) = await RawAsync("m1");
        ((bytes.Length * 16L) + (64 * 1024)).Should().BeLessThan(Encoding.UTF8.GetByteCount(json));
        (await _store.LoadMessagesAsync(ThreadId)).Single().MessageJson.Should().Be(json);
    }

    [Fact]
    public void A_frame_claiming_far_more_than_it_holds_is_refused_without_allocating_the_claim()
    {
        // A valid header declaring 900,000,000 bytes, then one 100-byte block: 18 bytes on disk.
        var blob = Frame(declared: 900_000_000, rleBytes: 100);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var act = () => SqliteMessageJson.Decode(blob, "liar");

        act.Should().Throw<InvalidDataException>().WithMessage("*'liar'*does not decode*");
        (GC.GetAllocatedBytesForCurrentThread() - before)
            .Should()
            .BeLessThan(64L * 1024 * 1024, "the buffer follows the frame's real output, not its header's claim");
    }

    [Fact]
    public void A_large_frame_with_a_damaged_claim_allocates_by_its_real_output_not_its_length()
    {
        // Eight million random letters make a frame of about 5 MB; its header then claims 900,000,000 bytes.
        // Sizing the buffer by the frame (16x) would rent 128 MiB before a byte of output was checked.
        var random = new Random(1072);
        var text = new string([.. Enumerable.Range(0, 8_000_000).Select(_ => (char)random.Next('a', 'z' + 1))]);
        var blob = WithClaim((byte[])SqliteMessageJson.Encode(text), 900_000_000);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var act = () => SqliteMessageJson.Decode(blob, "liar");

        act.Should().Throw<InvalidDataException>().WithMessage("*'liar'*does not decode*");
        (GC.GetAllocatedBytesForCurrentThread() - before)
            .Should()
            .BeLessThan(48L * 1024 * 1024, "the buffer grows only as real output fills it: 4 MiB, then 16 MiB");
    }

    public static TheoryData<string, byte[], string> BadBlobs() =>
        new()
        {
            { "empty", [], "unknown format (tag none)" },
            { "unknown tag", [7, 0x28, 0xB5, 0x2F, 0xFD], "unknown format (tag 7)" },
            { "not a frame", [1, 0xDE, 0xAD, 0xBE, 0xEF], "does not decode" },
            { "oversized frame", Frame(declared: 2_000_000_000, rleBytes: 100), "claiming 2000000000 bytes" },
            { "shorter than it claims", Frame(declared: 1_000, rleBytes: 100), "does not decode" },
            {
                "longer than it claims",
                Frame(declared: 50, rleBytes: 100),
                "does not decode: it holds more than the 50 bytes"
            },
        };

    [Theory]
    [MemberData(nameof(BadBlobs))]
    public async Task A_blob_that_cannot_be_decoded_loads_as_an_unreadable_row_beside_its_readable_siblings(
        string label,
        byte[] blob,
        string expected
    )
    {
        await AppendGoodBadGoodAsync();
        await SetRawAsync("bad", blob);

        await AssertOnlyBadIsUnreadableAsync($"*'bad'*{expected}*", label);
    }

    [Fact]
    public async Task A_flipped_byte_fails_the_row_checksum_and_only_that_row_is_unreadable()
    {
        await AppendGoodBadGoodAsync();
        var (_, bytes) = await RawAsync("bad");

        // Byte 5 is the frame header descriptor (after the tag and the 4-byte magic); bit 2 says the
        // frame ends in a checksum of its content. Without it, a flipped byte that still decodes would
        // load as wrong text.
        (bytes[5] & 0x04)
            .Should()
            .NotBe(0, "every compressed row is written with a content checksum");
        bytes[^1] ^= 0xFF;
        await SetRawAsync("bad", bytes);

        await AssertOnlyBadIsUnreadableAsync("*'bad'*does not decode*", "a flipped checksum byte");
    }

    /// <summary>A thread of three real messages: a compressed one, a compressed 'bad' one, a text one.</summary>
    private async Task AppendGoodBadGoodAsync()
    {
        await _store.AppendMessagesAsync(
            ThreadId,
            [
                Message("good1", GoodLarge),
                Message("bad", TextJson(new string('b', 3000)), timestamp: 2),
                Message("good2", GoodSmall, timestamp: 3),
            ]
        );
        (await RawAsync("bad")).Type.Should().Be("blob");
    }

    /// <summary>
    /// Every load returns all three rows with the good ones exact; resilient restore keeps the good two
    /// and reports 'bad'; strict conversion throws naming 'bad'.
    /// </summary>
    private async Task AssertOnlyBadIsUnreadableAsync(string expectedMessage, string because)
    {
        var loaded = await _store.LoadMessagesAsync(ThreadId);
        var range = await _store.LoadMessageRangeAsync(ThreadId, 1, 3, 10);

        foreach (var rows in new[] { loaded, range })
        {
            rows.Select(m => m.Id).Should().Equal(["good1", "bad", "good2"], because);
            rows[0].MessageJson.Should().Be(GoodLarge, because);
            rows[2].MessageJson.Should().Be(GoodSmall, because);
        }

        var skipped = new List<(PersistedMessage Row, Exception Error)>();
        var restored = MessagePersistenceConverter.FromPersistedMessagesResilient(
            loaded,
            (row, error) => skipped.Add((row, error))
        );

        restored.Cast<TextMessage>().Select(m => m.Text).Should().Equal([new string('g', 2000), "good two"], because);
        skipped.Should().ContainSingle(because);
        skipped[0].Row.Id.Should().Be("bad", because);
        skipped[0]
            .Error.Should()
            .BeOfType<JsonException>(because)
            .Which.Message.Should()
            .Match(expectedMessage, because);

        var strict = () => MessagePersistenceConverter.FromPersistedMessages(loaded);
        strict.Should().Throw<JsonException>(because).WithMessage(expectedMessage);
    }

    /// <summary>
    /// A tagged zstd frame whose header declares <paramref name="declared"/> bytes of content, holding
    /// one last block that repeats 'A' <paramref name="rleBytes"/> times.
    /// </summary>
    private static byte[] Frame(ulong declared, int rleBytes)
    {
        // Tag, magic, descriptor (8-byte content size, single segment), the size, then a block header:
        // last block, type RLE, size; and the byte to repeat.
        var frame = new byte[] { 1, 0x28, 0xB5, 0x2F, 0xFD, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x41 };
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(6), declared);
        var blockHeader = 1 | (1 << 1) | (rleBytes << 3);
        frame[14] = (byte)blockHeader;
        frame[15] = (byte)(blockHeader >> 8);
        frame[16] = (byte)(blockHeader >> 16);
        return frame;
    }

    /// <summary>
    /// <paramref name="blob"/> with its frame header's content size replaced by <paramref name="claim"/>. Expects
    /// the shape zstd writes for a few megabytes: no dictionary, a window byte, a 4-byte content size.
    /// </summary>
    private static byte[] WithClaim(byte[] blob, uint claim)
    {
        var descriptor = blob[5]; // after the tag and the 4-byte magic
        (descriptor >> 6).Should().Be(2, "a 4-byte content size");
        ((descriptor >> 5) & 1).Should().Be(0, "a window byte follows the descriptor");
        (descriptor & 3).Should().Be(0, "no dictionary id");
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(7), claim);
        return blob;
    }

    private static string TextJson(string text) => $$"""{"$type":"text","text":"{{text}}","role":"user"}""";

    private static string Json(string text) => $"{{\"text\":\"{text}\"}}";

    private static PersistedMessage Message(string id, string json, long timestamp = 1) =>
        new()
        {
            Id = id,
            ThreadId = ThreadId,
            RunId = "run-1",
            Timestamp = timestamp,
            MessageType = "TextMessage",
            Role = "User",
            MessageJson = json,
        };

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection($"Data Source={_databasePath};Pooling=False");
        await connection.OpenAsync();
        return connection;
    }

    private async Task<(string Type, byte[] Bytes)> RawAsync(string id)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT typeof(message_json), CAST(message_json AS BLOB) FROM messages WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue($"row {id} exists");
        return (reader.GetString(0), (byte[])reader.GetValue(1));
    }

    private async Task SetRawAsync(string id, byte[] value)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET message_json = $value WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$value", value);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }
}
