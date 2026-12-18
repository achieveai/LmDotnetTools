using System.Buffers;
using System.Text;
using Microsoft.Data.Sqlite;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Persistence.Sqlite;

/// <summary>
/// How <see cref="SqliteConversationStore"/> keeps <c>messages.message_json</c> on disk. A row of
/// <see cref="MinCompressedBytes"/> UTF-8 bytes or more is stored as a BLOB: one tag byte, then a zstd
/// frame that carries its own content size and checksum. A smaller row stays TEXT, as every row was
/// before. SQLite keeps each value's storage class, so a read tells the two apart row by row and no
/// old row is rewritten. An older build cannot read a BLOB row, so schema version 9 marks the file and
/// such a build refuses it on its first open: a host that has run this build rolls forward only.
/// </summary>
internal static class SqliteMessageJson
{
    /// <summary>
    /// Below this, a frame's own header and checksum eat most of what zstd saves. At or above it, JSON
    /// text shrinks: even random printable ASCII came out 7% smaller at 512 bytes.
    /// </summary>
    internal const int MinCompressedBytes = 512;

    /// <summary>
    /// The first byte of a BLOB row: a zstd frame follows. A future format (a trained dictionary, say)
    /// gets the next tag, and a build that does not know a tag refuses the row instead of guessing.
    /// </summary>
    internal const byte ZstdTag = 1;

    /// <summary>
    /// SQLite's default <c>SQLITE_MAX_LENGTH</c>: no TEXT row could have held more, so a frame that
    /// claims more is corrupt and is refused before anything is allocated for it.
    /// </summary>
    internal const int MaxDecodedBytes = 1_000_000_000;

    // zstd's default level: on real transcripts it shrank about as well as level 9 and wrote 2.5x faster.
    private const int CompressionLevel = 3;

    // Decode's first buffer: this many times the frame, plus a floor, up to a cap. No row of a 4,000-message
    // production sample shrank more than 15x or came near the cap, so a real row almost never needs a second
    // attempt. The cap keeps a large damaged frame from buying a large buffer before any output is checked.
    private const int FirstGuessRatio = 16;
    private const int FirstGuessFloor = 64 * 1024;
    private const int FirstGuessCap = 4 * 1024 * 1024;

    /// <summary>
    /// The value to bind for <paramref name="json"/>: the tagged zstd BLOB, or the string itself below
    /// <see cref="MinCompressedBytes"/>. Above <see cref="MaxDecodedBytes"/> it is the string too, so
    /// SQLite refuses the write as it always did instead of storing a row no read would accept.
    /// </summary>
    public static object Encode(string json)
    {
        var size = Encoding.UTF8.GetByteCount(json);
        if (size is < MinCompressedBytes or > MaxDecodedBytes)
        {
            return json;
        }

        var utf8 = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var written = Encoding.UTF8.GetBytes(json, utf8);
            using var compressor = new Compressor(CompressionLevel);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
            var frame = compressor.Wrap(utf8.AsSpan(0, written));
            var blob = new byte[frame.Length + 1];
            blob[0] = ZstdTag;
            frame.CopyTo(blob.AsSpan(1));
            return blob;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(utf8);
        }
    }

    /// <summary>
    /// The most bytes <see cref="Encode"/> can return as a BLOB for <paramref name="json"/>, or 0 when it stays
    /// TEXT. Computed before compressing, so a caller can reserve room for the result.
    /// </summary>
    public static long EncodedBound(string json)
    {
        var size = Encoding.UTF8.GetByteCount(json);
        return size is < MinCompressedBytes or > MaxDecodedBytes ? 0 : Compressor.GetCompressBound(size) + 1L;
    }

    /// <summary>
    /// Reads the <c>message_json</c> column at <paramref name="ordinal"/> of the current row, whichever
    /// form it was stored in.
    /// </summary>
    public static string Read(SqliteDataReader reader, int ordinal, string messageId) =>
        reader.GetValue(ordinal) switch
        {
            string json => json,
            byte[] blob => Decode(blob, messageId),
            var other => throw new InvalidDataException(
                $"Message '{messageId}' has message_json of type {other.GetType().Name}; expected text or a compressed blob."
            ),
        };

    /// <summary>
    /// The JSON a BLOB row holds. Throws <see cref="InvalidDataException"/>, naming the message, for an
    /// unknown tag, a frame that does not decode, fails its checksum or holds a different size than its
    /// header says, or one claiming more than <see cref="MaxDecodedBytes"/>.
    /// </summary>
    /// <remarks>
    /// The header's size is only a claim: a few damaged bytes can claim nearly 1 GB. So the buffer starts at
    /// <see cref="FirstGuessRatio"/> times the frame plus <see cref="FirstGuessFloor"/>, at most
    /// <see cref="FirstGuessCap"/> and never above the claim, and grows 4x only after zstd has filled it with
    /// real output. Memory therefore follows what the frame really decodes to: at most the cap, or 4x the
    /// output already produced. Each attempt decodes from the start, so the retries cost about a third of the
    /// final decode at most.
    /// </remarks>
    internal static string Decode(ReadOnlySpan<byte> blob, string messageId)
    {
        if (blob.IsEmpty || blob[0] != ZstdTag)
        {
            throw new InvalidDataException(
                $"Message '{messageId}' has message_json in an unknown format (tag {(blob.IsEmpty ? "none" : blob[0].ToString())}). A newer build wrote it, or the row is corrupt."
            );
        }

        var frame = blob[1..];
        try
        {
            var size = Decompressor.GetDecompressedSize(frame);
            if (size > MaxDecodedBytes)
            {
                throw new InvalidDataException(
                    $"Message '{messageId}' has a compressed message_json claiming {size} bytes, more than SQLite could have stored."
                );
            }

            var declared = (int)size;
            var capacity = (int)
                Math.Min(declared, Math.Min(((long)frame.Length * FirstGuessRatio) + FirstGuessFloor, FirstGuessCap));
            using var decompressor = new Decompressor();
            while (true)
            {
                var utf8 = ArrayPool<byte>.Shared.Rent(capacity);
                try
                {
                    // zstd checks the checksum and that the output is exactly the declared size; it answers
                    // false only when the output does not fit.
                    if (decompressor.TryUnwrap(frame, utf8.AsSpan(0, capacity), out var written))
                    {
                        return Encoding.UTF8.GetString(utf8, 0, written);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(utf8);
                }

                if (capacity == declared)
                {
                    throw new InvalidDataException(
                        $"Message '{messageId}' has a compressed message_json that does not decode: it holds more than the {declared} bytes it declares."
                    );
                }

                capacity = (int)Math.Min(declared, capacity * 4L);
            }
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException(
                $"Message '{messageId}' has a compressed message_json that does not decode.",
                ex
            );
        }
    }
}
