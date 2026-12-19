namespace AchieveAi.LmDotnetTools.LmMultiTurn.Persistence.Sqlite;

/// <summary>
/// Bounds the compression that appends and replaces do before they take the write connection, across every
/// caller of one <see cref="SqliteConversationStore"/>. At most <c>maxEncoders</c> rows compress at once, and
/// the compressed rows of callers that are encoding, waiting for the writer or writing hold at most
/// <c>maxRetainedBytes</c>. While the writer is busy, extra callers wait here holding only the strings they
/// came with, instead of spending CPU and memory on rows that cannot be written yet. The writer itself is never
/// held while a row compresses. <c>encode</c> replaces <see cref="SqliteMessageJson.Encode"/>, so a test can see a
/// row compress.
/// </summary>
internal sealed class SqliteEncodeBudget(int maxEncoders, long maxRetainedBytes, Func<string, object>? encode = null)
{
    /// <summary>Half the cores: compression must leave room for everything else the host runs.</summary>
    internal static readonly int DefaultMaxEncoders = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>
    /// Each row is charged its worst case, about its UTF-8 length, so about 64 MiB of JSON compresses or waits
    /// at once. The blobs actually held come to about half that on production messages.
    /// </summary>
    internal const long DefaultMaxRetainedBytes = 64L * 1024 * 1024;

    private readonly SemaphoreSlim _encoders = new(maxEncoders, maxEncoders);
    private readonly Func<string, object> _encode = encode ?? SqliteMessageJson.Encode;

    // One reservation waits at a time, so a large one is not passed over forever by small ones.
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly object _lock = new();
    private long _retained;
    private TaskCompletionSource? _released;

    /// <summary>Bytes held by reservations not yet disposed.</summary>
    internal long RetainedBytes
    {
        get
        {
            lock (_lock)
            {
                return _retained;
            }
        }
    }

    /// <summary>
    /// Waits until <paramref name="bytes"/> fit in the budget and holds them until the reservation is disposed.
    /// A request larger than the whole budget gets the whole budget, so that caller runs alone and must keep
    /// what it compresses within <see cref="Reservation.Bytes"/>. Zero bytes (rows that all stay TEXT) never
    /// waits.
    /// </summary>
    public async Task<Reservation> ReserveAsync(long bytes, CancellationToken ct)
    {
        bytes = Math.Min(bytes, maxRetainedBytes);
        if (bytes <= 0)
        {
            return default;
        }

        await _admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                Task released;
                lock (_lock)
                {
                    if (_retained + bytes <= maxRetainedBytes)
                    {
                        _retained += bytes;
                        return new Reservation(this, bytes);
                    }

                    _released ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    released = _released.Task;
                }

                await released.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _ = _admission.Release();
        }
    }

    /// <summary>
    /// The value <see cref="SqliteMessageJson.Encode"/> gives <paramref name="json"/>, once an encoder slot is free.
    /// </summary>
    public async Task<object> EncodeAsync(string json, CancellationToken ct)
    {
        await _encoders.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _encode(json);
        }
        finally
        {
            _ = _encoders.Release();
        }
    }

    private void Release(long bytes)
    {
        TaskCompletionSource? released;
        lock (_lock)
        {
            _retained -= bytes;
            released = _released;
            _released = null;
        }

        _ = released?.TrySetResult();
    }

    /// <summary>Bytes held in a <see cref="SqliteEncodeBudget"/>; disposing it gives them back.</summary>
    internal readonly struct Reservation(SqliteEncodeBudget? budget, long bytes) : IDisposable
    {
        /// <summary>The bytes granted: the request, or the whole budget when the request was larger.</summary>
        public long Bytes => bytes;

        public void Dispose() => budget?.Release(bytes);
    }
}
