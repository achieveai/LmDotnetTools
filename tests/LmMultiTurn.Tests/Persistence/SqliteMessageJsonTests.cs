using System.Buffers.Binary;
using System.Text;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LmMultiTurn.Tests.Persistence;

/// <summary>
/// How <see cref="SqliteConversationStore"/> stores <c>message_json</c>: large rows as tagged zstd BLOBs,
/// small rows and every row an older build wrote as TEXT, all read back exactly as written.
/// </summary>
public class SqliteMessageJsonTests : IAsyncLifetime
{
    private const string ThreadId = "thread-1";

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

    public static TheoryData<string, byte[], string> BadBlobs()
    {
        // A well-formed frame header declaring 2,000,000,000 bytes of content, then one RLE block.
        var bomb = new byte[] { 1, 0x28, 0xB5, 0x2F, 0xFD, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0, 0x23, 0x03, 0x00, 0x41 };
        BinaryPrimitives.WriteUInt64LittleEndian(bomb.AsSpan(6), 2_000_000_000);
        return new()
        {
            { "empty", [], "unknown format (tag none)" },
            { "unknown tag", [7, 0x28, 0xB5, 0x2F, 0xFD], "unknown format (tag 7)" },
            { "not a frame", [1, 0xDE, 0xAD, 0xBE, 0xEF], "does not decode" },
            { "oversized frame", bomb, "claiming 2000000000 bytes" },
        };
    }

    [Theory]
    [MemberData(nameof(BadBlobs))]
    public async Task A_blob_that_cannot_be_decoded_fails_loud_naming_the_message(
        string label,
        byte[] blob,
        string expected
    )
    {
        await _store.AppendMessagesAsync(ThreadId, [Message("bad", Json("placeholder"))]);
        await SetRawAsync("bad", blob);

        var act = async () => await _store.LoadMessagesAsync(ThreadId);

        await act.Should().ThrowAsync<InvalidDataException>(label).WithMessage($"*'bad'*{expected}*");
    }

    [Fact]
    public async Task A_compressed_row_carries_a_checksum_that_catches_a_flipped_byte()
    {
        await _store.AppendMessagesAsync(ThreadId, [Message("m1", Json(new string('q', 3000)))]);
        var (_, bytes) = await RawAsync("m1");

        // Byte 5 is the frame header descriptor (after the tag and the 4-byte magic); bit 2 says the
        // frame ends in a checksum of its content. Without it, a flipped byte that still decodes would
        // load as wrong text.
        (bytes[5] & 0x04)
            .Should()
            .NotBe(0, "every compressed row is written with a content checksum");
        bytes[^1] ^= 0xFF;
        await SetRawAsync("m1", bytes);

        var act = async () => await _store.LoadMessagesAsync(ThreadId);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*'m1'*does not decode*");
    }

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
