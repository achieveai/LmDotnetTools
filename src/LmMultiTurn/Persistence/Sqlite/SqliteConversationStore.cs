using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Identity;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmMultiTurn.UsageAccounting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Persistence.Sqlite;

/// <summary>
/// SQLite implementation of conversation, run-ledger, lifecycle, and durable input-admission persistence.
/// Uses a factory pattern for connection pooling and lazy schema initialization.
/// </summary>
public sealed class SqliteConversationStore
    : IConversationStore,
        IConversationListingStore,
        IConversationRelationStore,
        IConversationMetadataBatchStore,
        IConversationThreadIdLookupStore,
        IConversationOwnershipStore,
        IConversationUsageStore,
        IRunLedgerStore,
        IRunLifecycleStore,
        IInputAcceptanceStore,
        IAsyncDisposable
{
    private const int ListingBackfillBatchSize = 100;
    private const string ListingBackfillName = "thread-metadata-v7";

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly bool _ownsFactory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);

    // One gate per thread id, so a metadata write waits only for writes to the same thread. A gate leaves the map
    // with its last user, so the map holds only threads being written. SQLite compares thread_id bytewise, hence
    // Ordinal. Locked on itself.
    private readonly Dictionary<string, MetadataGate> _metadataGates = new(StringComparer.Ordinal);
    private bool _schemaInitialized;
    private bool _disposed;

    /// <summary>
    /// Bounds the compression appends and replaces do before taking the write connection, across every caller.
    /// Tests swap in a small one.
    /// </summary>
    internal SqliteEncodeBudget EncodeBudget { get; init; } =
        new(SqliteEncodeBudget.DefaultMaxEncoders, SqliteEncodeBudget.DefaultMaxRetainedBytes);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    /// <summary>
    /// Creates a SqliteConversationStore with the specified connection factory.
    /// </summary>
    /// <param name="connectionFactory">The connection factory to use.</param>
    /// <param name="ownsFactory">If true, the store will dispose the factory when disposed.</param>
    public SqliteConversationStore(ISqliteConnectionFactory connectionFactory, bool ownsFactory = false)
        : this(connectionFactory, NullLogger<SqliteConversationStore>.Instance, ownsFactory) { }

    /// <summary>
    /// Creates a SqliteConversationStore with the specified connection factory and migration logger.
    /// </summary>
    /// <param name="connectionFactory">The connection factory to use.</param>
    /// <param name="logger">Logger for schema data-migration progress.</param>
    /// <param name="ownsFactory">If true, the store will dispose the factory when disposed.</param>
    public SqliteConversationStore(
        ISqliteConnectionFactory connectionFactory,
        ILogger<SqliteConversationStore> logger,
        bool ownsFactory = false
    )
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _connectionFactory = connectionFactory;
        _logger = logger;
        _ownsFactory = ownsFactory;
    }

    /// <summary>
    /// Creates a SqliteConversationStore with a new connection factory for the specified database path.
    /// </summary>
    /// <param name="databasePath">Path to the SQLite database file.</param>
    /// <param name="maxConnections">
    /// Maximum number of concurrent read connections. Writes queue for one more connection of their own.
    /// </param>
    public SqliteConversationStore(string databasePath, int maxConnections = 5)
        : this(
            new SqliteConnectionFactory(databasePath, maxConnections),
            NullLogger<SqliteConversationStore>.Instance,
            ownsFactory: true
        ) { }

    /// <summary>
    /// Creates a SqliteConversationStore with a new connection factory and migration logger.
    /// </summary>
    /// <param name="databasePath">Path to the SQLite database file.</param>
    /// <param name="logger">Logger for schema data-migration progress.</param>
    /// <param name="maxConnections">
    /// Maximum number of concurrent read connections. Writes queue for one more connection of their own.
    /// </param>
    public SqliteConversationStore(string databasePath, ILogger<SqliteConversationStore> logger, int maxConnections = 5)
        : this(new SqliteConnectionFactory(databasePath, maxConnections), logger, ownsFactory: true) { }

    /// <inheritdoc />
    public async Task AppendMessagesAsync(
        string threadId,
        IReadOnlyList<PersistedMessage> messages,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(messages);

        if (messages.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        var forkPoint = await ForkHistory.ForkPointAsync(this, threadId, ct).ConfigureAwait(false);

        // Compress before taking the write connection: every thread's writes wait on it. The budget's
        // reservation lasts until the write is done, so callers stuck behind a busy writer stop compressing.
        // A batch that would need more than the whole budget compresses only the rows that fit in it; the rest
        // are written as the TEXT they came as, so no caller holds more compressed bytes than the budget.
        ct.ThrowIfCancellationRequested();
        var ordered = MessageSequence.BatchOrder(messages);
        var bounds = ordered.ConvertAll(m =>
        {
            ct.ThrowIfCancellationRequested();
            return SqliteMessageJson.EncodedBound(m.MessageJson);
        });
        using var reservation = await EncodeBudget.ReserveAsync(bounds.Sum(), ct).ConfigureAwait(false);
        var room = reservation.Bytes;
        var rows = new List<(PersistedMessage Message, object Json)>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var json = ordered[i].MessageJson;
            if (bounds[i] == 0 || bounds[i] > room)
            {
                rows.Add((ordered[i], json));
                continue;
            }

            room -= bounds[i];
            rows.Add(
                (
                    ordered[i],
                    await EncodeBudget.EncodeAsync(() => SqliteMessageJson.Encode(json), ct).ConfigureAwait(false)
                )
            );
        }

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        // BEGIN IMMEDIATE, not deferred: the sequence is read (MAX) and then extended (INSERT) inside
        // this transaction, and two processes appending to the same thread must serialize on the
        // write lock from the READ onward or both would compute the same next Seq.
        using var transaction = connection.BeginTransaction(deferred: false);

        try
        {
            var next = await BackfillLegacySeqAsync(connection, transaction, threadId, ct).ConfigureAwait(false);

            // A fork with no rows of its own yet continues numbering, and the parent chain, from its
            // fork point.
            string? parent;
            if (next == 0 && forkPoint is not null)
            {
                next = forkPoint.Seq;
                parent = forkPoint.MessageId;
            }
            else
            {
                parent = await LastMessageIdAsync(connection, transaction, threadId, ct).ConfigureAwait(false);
            }

            foreach (var (message, json) in rows)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO messages (
                        id, thread_id, run_id, parent_run_id, generation_id,
                        message_order_idx, timestamp, message_type, role, from_agent, message_json, seq,
                        parent_message_id
                    ) VALUES (
                        $id, $thread_id, $run_id, $parent_run_id, $generation_id,
                        $message_order_idx, $timestamp, $message_type, $role, $from_agent, $message_json, $seq,
                        $parent_message_id
                    );
                    """;

                // The store owns Seq and the parent; whatever the caller put on the row is ignored.
                _ = command.Parameters.AddWithValue("$seq", ++next);
                _ = command.Parameters.AddWithValue("$parent_message_id", (object?)parent ?? DBNull.Value);
                parent = message.Id;
                _ = command.Parameters.AddWithValue("$id", message.Id);
                _ = command.Parameters.AddWithValue("$thread_id", message.ThreadId);
                _ = command.Parameters.AddWithValue("$run_id", message.RunId);
                _ = command.Parameters.AddWithValue("$parent_run_id", (object?)message.ParentRunId ?? DBNull.Value);
                _ = command.Parameters.AddWithValue("$generation_id", (object?)message.GenerationId ?? DBNull.Value);
                _ = command.Parameters.AddWithValue(
                    "$message_order_idx",
                    (object?)message.MessageOrderIdx ?? DBNull.Value
                );
                _ = command.Parameters.AddWithValue("$timestamp", message.Timestamp);
                _ = command.Parameters.AddWithValue("$message_type", message.MessageType);
                _ = command.Parameters.AddWithValue("$role", message.Role);
                _ = command.Parameters.AddWithValue("$from_agent", (object?)message.FromAgent ?? DBNull.Value);
                _ = command.Parameters.AddWithValue("$message_json", json);

                _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <summary>
    /// Numbers every row of <paramref name="threadId"/> that predates the <c>seq</c> column, in
    /// <c>(timestamp, message_order_idx, rowid)</c> order after the highest existing Seq, and returns
    /// the thread's watermark afterwards. Idempotent: a thread with no null rows is one
    /// <c>MAX(seq)</c> read. Runs inside the caller's write transaction so the backfill and the
    /// append that triggered it commit together.
    /// </summary>
    private static async Task<long> BackfillLegacySeqAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string threadId,
        CancellationToken ct
    )
    {
        long watermark;
        using (var max = connection.CreateCommand())
        {
            max.Transaction = transaction;
            max.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM messages WHERE thread_id = $thread_id;";
            _ = max.Parameters.AddWithValue("$thread_id", threadId);
            watermark = Convert.ToInt64(
                await max.ExecuteScalarAsync(ct).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture
            );
        }

        // Through the (thread_id, seq) index, which finds the null rows directly. Left to itself the
        // planner serves the ORDER BY from idx_messages_thread_id instead and reads every row of the
        // thread to test seq, which sits after message_json and so walks its overflow pages: hundreds
        // of ms on a long thread, under the write lock, on every append, to find nothing.
        var legacyIds = new List<string>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT id FROM messages INDEXED BY idx_messages_thread_seq
                WHERE thread_id = $thread_id AND seq IS NULL
                ORDER BY timestamp ASC, message_order_idx ASC, rowid ASC;
                """;
            _ = select.Parameters.AddWithValue("$thread_id", threadId);
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                legacyIds.Add(reader.GetString(0));
            }
        }

        foreach (var id in legacyIds)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE messages SET seq = $seq WHERE id = $id AND thread_id = $thread_id;";
            _ = update.Parameters.AddWithValue("$seq", ++watermark);
            _ = update.Parameters.AddWithValue("$id", id);
            _ = update.Parameters.AddWithValue("$thread_id", threadId);
            _ = await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return watermark;
    }

    /// <summary>The id of the thread's last row in append order, or null when it has none.</summary>
    private static async Task<string?> LastMessageIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string threadId,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM messages WHERE thread_id = $thread_id ORDER BY seq DESC LIMIT 1;";
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    /// <inheritdoc />
    public async Task<long> GetMessageWatermarkAsync(string threadId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        long own;
        await using (var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM messages WHERE thread_id = $thread_id;";
            _ = command.Parameters.AddWithValue("$thread_id", threadId);

            own = Convert.ToInt64(
                await command.ExecuteScalarAsync(ct).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture
            );
        }

        return await ForkHistory.WatermarkAsync(this, threadId, own, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PersistedMessage>> LoadMessageRangeAsync(
        string threadId,
        long fromSeq,
        long toSeq,
        int limit,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        return await ForkHistory
            .RangeAsync(
                this,
                threadId,
                fromSeq,
                toSeq,
                limit,
                (from, to, max) => LoadOwnMessageRangeAsync(threadId, from, to, max, ct),
                ct
            )
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<PersistedMessage>> LoadOwnMessageRangeAsync(
        string threadId,
        long fromSeq,
        long toSeq,
        int limit,
        CancellationToken ct
    )
    {
        if (limit <= 0 || toSeq < fromSeq)
        {
            return [];
        }

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            {MessageSelectSql}
            WHERE thread_id = $thread_id AND seq >= $from_seq AND seq <= $to_seq
            ORDER BY seq ASC
            LIMIT $limit;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$from_seq", fromSeq);
        _ = command.Parameters.AddWithValue("$to_seq", toSeq);
        _ = command.Parameters.AddWithValue("$limit", limit);

        var messages = new List<PersistedMessage>();

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            messages.Add(ReadMessage(reader));
        }

        return messages;
    }

    /// <inheritdoc />
    public async Task NumberLegacyMessagesAsync(string threadId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        // BEGIN IMMEDIATE, like an append: the backfill reads MAX(seq) and then writes after it.
        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            _ = await BackfillLegacySeqAsync(connection, transaction, threadId, ct).ConfigureAwait(false);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task ReplaceMessageAsync(string threadId, PersistedMessage replacement, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(replacement);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        // As in an append: compress within the budget, before the write connection. A row too big for the
        // whole budget stays TEXT.
        ct.ThrowIfCancellationRequested();
        var bound = SqliteMessageJson.EncodedBound(replacement.MessageJson);
        using var reservation = await EncodeBudget.ReserveAsync(bound, ct).ConfigureAwait(false);
        var json =
            bound == 0 || bound > reservation.Bytes
                ? replacement.MessageJson
                : await EncodeBudget
                    .EncodeAsync(() => SqliteMessageJson.Encode(replacement.MessageJson), ct)
                    .ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        // Preserve the existing timestamp and seq (neither is in the SET list) so load ordering stays
        // stable when a deferred placeholder is later resolved: a replacement is a mutation in place,
        // not an append, and must not move the watermark.
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE messages SET
                run_id = $run_id,
                parent_run_id = $parent_run_id,
                generation_id = $generation_id,
                message_order_idx = $message_order_idx,
                message_type = $message_type,
                role = $role,
                from_agent = $from_agent,
                message_json = $message_json
            WHERE id = $id AND thread_id = $thread_id;
            """;

        _ = command.Parameters.AddWithValue("$id", replacement.Id);
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$run_id", replacement.RunId);
        _ = command.Parameters.AddWithValue("$parent_run_id", (object?)replacement.ParentRunId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$generation_id", (object?)replacement.GenerationId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$message_order_idx", (object?)replacement.MessageOrderIdx ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$message_type", replacement.MessageType);
        _ = command.Parameters.AddWithValue("$role", replacement.Role);
        _ = command.Parameters.AddWithValue("$from_agent", (object?)replacement.FromAgent ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$message_json", json);

        var rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (rows == 0)
        {
            throw new InvalidOperationException($"Message '{replacement.Id}' not found in thread '{threadId}'.");
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PersistedMessage>> LoadMessagesAsync(
        string threadId,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        // Append order: sequenced rows first by seq, then any legacy rows (seq IS NULL) by the
        // (timestamp, idx, rowid) order the backfill will later assign them - see MessageSequence.Order
        // and BackfillLegacySeqAsync. The rowid tiebreak is load-bearing: message_order_idx restarts per
        // generation, so two legacy rows can tie on both keys, and the order a reader saw before the
        // first append must be the order Seq records after it.
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            {MessageSelectSql}
            WHERE thread_id = $thread_id
            ORDER BY (seq IS NULL) ASC, seq ASC, timestamp ASC, message_order_idx ASC, rowid ASC;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);

        var messages = new List<PersistedMessage>();

        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                messages.Add(ReadMessage(reader));
            }
        }

        // Release the pooled connection first: the shared history is read through this store again.
        await connection.DisposeAsync().ConfigureAwait(false);
        return await ForkHistory.LoadAsync(this, threadId, messages, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SaveMetadataAsync(string threadId, ThreadMetadata metadata, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(metadata);

        // Under the update's lock: a save landing between an update's read and write would be lost (#745).
        var gate = await EnterMetadataGateAsync(threadId, ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await SaveMetadataCoreAsync(threadId, metadata, ct).ConfigureAwait(false);
        }
        finally
        {
            LeaveMetadataGate(threadId, gate, entered: true);
        }
    }

    /// <summary>Orders metadata writes to one thread. <see cref="Users"/> is guarded by the gate map.</summary>
    private sealed class MetadataGate
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);

        public int Users;
    }

    /// <summary>Gates in the map: threads with a metadata write running or queued. For tests.</summary>
    internal int MetadataGateCount
    {
        get
        {
            lock (_metadataGates)
            {
                return _metadataGates.Count;
            }
        }
    }

    /// <summary>
    /// Takes the gate that orders metadata writes to <paramref name="threadId"/>. It is not re-entrant. Pair it with
    /// <see cref="LeaveMetadataGate"/>; a cancelled wait leaves the gate itself.
    /// </summary>
    private async Task<MetadataGate> EnterMetadataGateAsync(string threadId, CancellationToken ct)
    {
        MetadataGate? gate;
        lock (_metadataGates)
        {
            if (!_metadataGates.TryGetValue(threadId, out gate))
            {
                gate = new MetadataGate();
                _metadataGates.Add(threadId, gate);
            }

            // Counted before the wait, so the gate stays in the map for as long as anyone may still take it.
            gate.Users++;
        }

        try
        {
            await gate.Lock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            LeaveMetadataGate(threadId, gate, entered: false);
            throw;
        }

        return gate;
    }

    private void LeaveMetadataGate(string threadId, MetadataGate gate, bool entered)
    {
        lock (_metadataGates)
        {
            if (entered)
            {
                // An async waiter resumes on another thread, never inside this lock.
                _ = gate.Lock.Release();
            }

            if (--gate.Users == 0)
            {
                _ = _metadataGates.Remove(threadId);
            }
        }
    }

    /// <summary>Writes the row. The caller must hold the thread's metadata gate.</summary>
    private async Task SaveMetadataCoreAsync(string threadId, ThreadMetadata metadata, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        // Checked again once the write connection is ours. The gate is per thread, so a dispose does not wait for
        // it; a write queued on the connection meanwhile must not go through a factory this store does not own.
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Serialize extensible fields to JSON
        var metadataJson = SerializeMetadataExtensions(metadata);

        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO thread_metadata (
                thread_id, current_run_id, last_updated, metadata_json,
                tenant_id, owner_user_id, owner_app_id, visibility,
                deleted_at, forked_from_thread_id, subagent_parent_thread_id)
            VALUES (
                $thread_id, $current_run_id, $last_updated, $metadata_json,
                $tenant_id, $owner_user_id, $owner_app_id, $visibility,
                $deleted_at, $forked_from_thread_id, $subagent_parent_thread_id)
            ON CONFLICT(thread_id) DO UPDATE SET
                current_run_id = excluded.current_run_id,
                last_updated = excluded.last_updated,
                metadata_json = excluded.metadata_json,
                tenant_id = excluded.tenant_id,
                owner_user_id = excluded.owner_user_id,
                owner_app_id = excluded.owner_app_id,
                visibility = excluded.visibility,
                deleted_at = excluded.deleted_at,
                forked_from_thread_id = excluded.forked_from_thread_id,
                subagent_parent_thread_id = excluded.subagent_parent_thread_id;
            """;

        var listingValues = ListingProjectionValues.FromMetadata(metadata);
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$current_run_id", (object?)metadata.CurrentRunId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$last_updated", metadata.LastUpdated);
        _ = command.Parameters.AddWithValue("$metadata_json", (object?)metadataJson ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$tenant_id", (object?)metadata.TenantId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$owner_user_id", (object?)metadata.OwnerUserId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$owner_app_id", (object?)metadata.OwnerAppId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$visibility", (object?)metadata.Visibility?.ToString() ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$deleted_at", (object?)listingValues.DeletedAt ?? DBNull.Value);
        _ = command.Parameters.AddWithValue(
            "$forked_from_thread_id",
            (object?)listingValues.ForkedFromThreadId ?? DBNull.Value
        );
        _ = command.Parameters.AddWithValue(
            "$subagent_parent_thread_id",
            (object?)listingValues.SubAgentParentThreadId ?? DBNull.Value
        );

        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ThreadMetadata?> LoadMetadataAsync(string threadId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT thread_id, current_run_id, last_updated, metadata_json,
                   tenant_id, owner_user_id, owner_app_id, visibility
            FROM thread_metadata
            WHERE thread_id = $thread_id;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return !await reader.ReadAsync(ct).ConfigureAwait(false) ? null : ReadMetadata(reader);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, ThreadMetadata>> LoadMetadataBatchAsync(
        IReadOnlyCollection<string> threadIds,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadIds);

        var rows = new Dictionary<string, ThreadMetadata>(StringComparer.Ordinal);
        if (threadIds.Count == 0)
        {
            return rows;
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {MetadataColumns}
            FROM thread_metadata
            WHERE thread_id IN (SELECT value FROM json_each($ids));
            """;
        _ = command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(threadIds, JsonOptions));

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var metadata = ReadMetadata(reader);
            rows[metadata.ThreadId] = metadata;
        }

        return rows;
    }

    /// <inheritdoc />
    public async Task UpdateMetadataAsync(
        string threadId,
        Func<ThreadMetadata?, ThreadMetadata> update,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(update);

        // Serialize the read-modify-write so concurrent property-bag updates for the same thread cannot
        // clobber each other (matches the other stores' atomic UpdateMetadataAsync). Other threads' writes go on.
        var gate = await EnterMetadataGateAsync(threadId, ct).ConfigureAwait(false);
        try
        {
            // A writer that was queued when the store was disposed must not write through a factory it may not own.
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = await LoadMetadataAsync(threadId, ct).ConfigureAwait(false);
            var updated = update(existing);
            await SaveMetadataCoreAsync(threadId, updated, ct).ConfigureAwait(false);
        }
        finally
        {
            LeaveMetadataGate(threadId, gate, entered: true);
        }
    }

    /// <inheritdoc />
    public async Task AppendUsageAsync(
        ConversationUsageAggregate aggregate,
        IReadOnlyList<UsageRecord> changedRecords,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        ArgumentNullException.ThrowIfNull(changedRecords);
        if (aggregate.SchemaVersion > ConversationUsageProjection.CurrentSchemaVersion)
        {
            throw new NotSupportedException(
                $"Usage schema version {aggregate.SchemaVersion} is newer than version "
                    + $"{ConversationUsageProjection.CurrentSchemaVersion} this build understands."
            );
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            var existingSchemaVersion = await ReadUsageSchemaVersionAsync(
                    connection,
                    transaction,
                    aggregate.RootConversationId,
                    ct
                )
                .ConfigureAwait(false);
            if (existingSchemaVersion > ConversationUsageProjection.CurrentSchemaVersion)
            {
                throw new NotSupportedException(
                    $"Usage for thread '{aggregate.RootConversationId}' is at schema version "
                        + $"{existingSchemaVersion}, which is newer than version "
                        + $"{ConversationUsageProjection.CurrentSchemaVersion} this build understands."
                );
            }

            var hasRecords =
                changedRecords.Count == 0
                && await HasUsageRecordsAsync(connection, transaction, aggregate.RootConversationId, ct)
                    .ConfigureAwait(false);
            var aggregateJson = changedRecords.Count == 0 && !hasRecords ? JsonSerializer.Serialize(aggregate) : null;
            await UpsertUsageStateAsync(connection, transaction, aggregate, aggregateJson, ct).ConfigureAwait(false);
            await UpsertUsageRecordsAsync(connection, transaction, aggregate.RootConversationId, changedRecords, ct)
                .ConfigureAwait(false);
            transaction.Commit();
        }
        catch
        {
            RollbackQuietly(transaction);
            throw;
        }
    }

    /// <summary>
    /// Test seam, null outside tests: runs in <see cref="LoadUsageAsync"/> between its read of the usage state and its
    /// read of the records, so a test can commit a write in between.
    /// </summary>
    internal Func<Task>? UsageStateReadForTest { get; set; }

    /// <inheritdoc />
    public async Task<ConversationUsageSnapshot?> LoadUsageAsync(string threadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        // Deferred: a read transaction, so both reads see one snapshot without taking the write lock. The
        // parameterless BeginTransaction is BEGIN IMMEDIATE, which made this read queue behind every writer.
        using var transaction = connection.BeginTransaction(deferred: true);
        try
        {
            int schemaVersion;
            long foldedRevision;
            UsageCompleteness completeness;
            ConversationUsageAggregate? aggregate;
            using (var state = connection.CreateCommand())
            {
                state.Transaction = transaction;
                state.CommandText = """
                    SELECT schema_version, folded_revision, completeness, aggregate_json
                    FROM conversation_usage_state
                    WHERE thread_id = $thread_id;
                    """;
                _ = state.Parameters.AddWithValue("$thread_id", threadId);
                await using var reader = await state.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    transaction.Commit();
                    return null;
                }

                schemaVersion = reader.GetInt32(0);
                foldedRevision = reader.GetInt64(1);
                completeness = ReadUsageCompleteness(reader.GetInt32(2), threadId);
                aggregate = reader.IsDBNull(3)
                    ? null
                    : DeserializeMigrationAggregate(threadId, reader.GetString(3)) with
                    {
                        SchemaVersion = schemaVersion,
                        FoldedRevision = foldedRevision,
                        Completeness = completeness,
                    };
            }

            if (UsageStateReadForTest is { } stateRead)
            {
                await stateRead().ConfigureAwait(false);
            }

            var records = new List<UsageRecord>();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT provider_attempt_id, revision, record_json, occurred_at_utc_ticks
                    FROM conversation_usage_records
                    WHERE thread_id = $thread_id
                    ORDER BY provider_attempt_id;
                    """;
                _ = command.Parameters.AddWithValue("$thread_id", threadId);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var record = DeserializeUsageRecord(reader.GetString(2), threadId, reader.GetString(0));
                    records.Add(
                        record with
                        {
                            Revision = reader.GetInt64(1),
                            OccurredAtUtc = reader.IsDBNull(3)
                                ? null
                                : new DateTimeOffset(new DateTime(reader.GetInt64(3), DateTimeKind.Utc)),
                        }
                    );
                }
            }

            transaction.Commit();
            return new ConversationUsageSnapshot
            {
                SchemaVersion = schemaVersion,
                FoldedRevision = foldedRevision,
                Completeness = completeness,
                Aggregate = records.Count == 0 ? aggregate : null,
                Records = records,
            };
        }
        catch
        {
            RollbackQuietly(transaction);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task DeleteThreadAsync(string threadId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var transaction = connection.BeginTransaction();

        try
        {
            // Every thread-scoped table carries a thread_id column; clear the thread's rows from
            // each in the same transaction. Deleting only messages + thread_metadata left run,
            // admission, and ledger rows orphaned, so recreating the same thread id and replaying
            // an idempotency key saw a stale acceptance and returned queued:false. The names are
            // fixed literals (not caller input), so interpolating them into the DELETE is safe.
            string[] threadScopedTables =
            [
                "messages",
                "conversation_usage_records",
                "conversation_usage_state",
                "thread_metadata",
                "run_ledger",
                "run_lifecycle",
                "run_deferred_calls",
                "accepted_inputs",
                "input_acceptances",
                "notify_waits",
            ];

            foreach (var table in threadScopedTables)
            {
                using var deleteCmd = connection.CreateCommand();
                deleteCmd.Transaction = transaction;
                deleteCmd.CommandText = $"DELETE FROM {table} WHERE thread_id = $thread_id;";
                _ = deleteCmd.Parameters.AddWithValue("$thread_id", threadId);
                _ = await deleteCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListThreadIdsByPrefixAsync(string prefix, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        var upperBound = PrefixUpperBound(prefix);
        command.CommandText = upperBound is null
            ? """
                SELECT thread_id
                FROM thread_metadata
                WHERE thread_id >= $prefix
                ORDER BY thread_id;
                """
            : """
                SELECT thread_id
                FROM thread_metadata
                WHERE thread_id >= $prefix
                  AND thread_id < $upperBound
                ORDER BY thread_id;
                """;
        _ = command.Parameters.AddWithValue("$prefix", prefix);
        if (upperBound is not null)
        {
            _ = command.Parameters.AddWithValue("$upperBound", upperBound);
        }

        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConversationParentLink>> ListSubAgentParentLinksAsync(
        CancellationToken ct = default
    )
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT thread_id, subagent_parent_thread_id
            FROM thread_metadata INDEXED BY idx_thread_metadata_subagent_parent
            WHERE subagent_parent_thread_id IS NOT NULL
            ORDER BY subagent_parent_thread_id, thread_id;
            """;

        var links = new List<ConversationParentLink>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            links.Add(new ConversationParentLink(reader.GetString(0), reader.GetString(1)));
        }

        return links;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListDirectForkThreadIdsAsync(
        string threadId,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT thread_id
            FROM thread_metadata INDEXED BY idx_thread_metadata_fork_parent
            WHERE forked_from_thread_id = $thread_id
            ORDER BY thread_id;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);

        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    private static string? PrefixUpperBound(string prefix)
    {
        var characters = prefix.ToCharArray();
        for (var index = characters.Length - 1; index >= 0; index--)
        {
            if (characters[index] == char.MaxValue)
            {
                continue;
            }

            characters[index]++;
            return new string(characters, 0, index + 1);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ThreadMetadata>> ListThreadsAsync(
        int limit = 50,
        int offset = 0,
        ConversationListOptions? options = null,
        CancellationToken ct = default
    ) => await ListThreadsCoreAsync(scope: null, limit, offset, options, ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ThreadMetadata>> ListThreadsAsync(
        ConversationListScope scope,
        int limit = 50,
        int offset = 0,
        ConversationListOptions? options = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(scope);
        return await ListThreadsCoreAsync(scope, limit, offset, options, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConversationListingRow>> ListConversationRowsAsync(
        IReadOnlySet<string> propertyKeys,
        ConversationListScope? scope = null,
        int limit = 50,
        int offset = 0,
        ConversationListOptions? options = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(propertyKeys);

        var keys = new HashSet<string>(propertyKeys, StringComparer.Ordinal);
        var listOptions = options ?? ConversationListOptions.Default;
        if (listOptions.SortOrder == ConversationSortOrder.Created)
        {
            var metadata = await ListThreadsCoreAsync(scope, limit, offset, listOptions, ct).ConfigureAwait(false);
            return [.. metadata.Select(row => ConversationListingRow.FromMetadata(row, keys))];
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);
        using var snapshot = connection.BeginTransaction(deferred: true);
        using var pageQuery = CreateLastUsedPageCommand(
            connection,
            snapshot,
            scope,
            listOptions,
            ListingPageColumns,
            limit,
            offset
        );
        var page = await ReadListingPageAsync(pageQuery, ct).ConfigureAwait(false);
        var properties = await ReadListingPropertiesAsync(connection, snapshot, page, keys, ct).ConfigureAwait(false);
        snapshot.Commit();

        return
        [
            .. page.Select(row => new ConversationListingRow
            {
                ThreadId = row.ThreadId,
                LastUpdated = row.LastUpdated,
                TenantId = row.TenantId,
                OwnerUserId = row.OwnerUserId,
                OwnerAppId = row.OwnerAppId,
                Visibility = row.Visibility,
                Properties =
                    properties.GetValueOrDefault(row.ThreadId)
                    ?? new Dictionary<string, string?>(StringComparer.Ordinal),
            }),
        ];
    }

    private const string MetadataColumns =
        "thread_id, current_run_id, last_updated, metadata_json, tenant_id, owner_user_id, owner_app_id, visibility";

    // Everything ConversationListOptions.CreationTimestampOf and Order read: the id and last_updated.
    private const string CreatedKeyColumns = "t.thread_id, t.last_updated";
    private const string ListingPageColumns =
        "t.thread_id, t.last_updated, t.tenant_id, t.owner_user_id, t.owner_app_id, t.visibility";

    private async Task<IReadOnlyList<ThreadMetadata>> ListThreadsCoreAsync(
        ConversationListScope? scope,
        int limit,
        int offset,
        ConversationListOptions? options,
        CancellationToken ct
    )
    {
        var listOptions = options ?? ConversationListOptions.Default;
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);
        using var snapshot = connection.BeginTransaction(deferred: true);

        IReadOnlyList<ThreadMetadata> result;
        if (listOptions.SortOrder == ConversationSortOrder.Created)
        {
            using var keyQuery = CreateCreatedKeyCommand(connection, snapshot, scope, listOptions);
            result = await ReadCreatedPageAsync(keyQuery, listOptions, limit, offset, ct).ConfigureAwait(false);
        }
        else
        {
            using var pageQuery = CreateLastUsedPageCommand(
                connection,
                snapshot,
                scope,
                listOptions,
                "t.thread_id",
                limit,
                offset
            );
            var page = await ReadThreadIdsAsync(pageQuery, ct).ConfigureAwait(false);
            result = await ReadMetadataPageAsync(connection, snapshot, page, ct).ConfigureAwait(false);
        }

        snapshot.Commit();
        return result;
    }

    private static SqliteCommand CreateLastUsedPageCommand(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ConversationListScope? scope,
        ConversationListOptions options,
        string selectColumns,
        int limit,
        int offset
    )
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        var scopeClause = BindScope(command, scope);
        var exclusionClause = BuildPrefixExclusionClause(command, options, "t.thread_id");
        var deletedClause = DeletedExclusionClause(options, "t.deleted_at");
        command.CommandText = FormattableString.Invariant(
            $"""
            SELECT {selectColumns}
            FROM thread_metadata t INDEXED BY idx_thread_metadata_last_used_cover
            WHERE {scopeClause}
              AND {exclusionClause}
              AND {deletedClause}
            ORDER BY t.last_updated DESC, t.thread_id DESC
            LIMIT $limit OFFSET $offset;
            """
        );
        _ = command.Parameters.AddWithValue("$limit", limit);
        _ = command.Parameters.AddWithValue("$offset", offset);
        return command;
    }

    private static SqliteCommand CreateCreatedKeyCommand(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ConversationListScope? scope,
        ConversationListOptions options
    )
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        var scopeClause = BindScope(command, scope);
        var exclusionClause = BuildPrefixExclusionClause(command, options, "t.thread_id");
        var deletedClause = DeletedExclusionClause(options, "t.deleted_at");
        command.CommandText = FormattableString.Invariant(
            $"""
            SELECT {CreatedKeyColumns}
            FROM thread_metadata t
            WHERE {scopeClause}
              AND {exclusionClause}
              AND {deletedClause};
            """
        );
        return command;
    }

    private static string BindScope(SqliteCommand command, ConversationListScope? scope)
    {
        if (scope is null)
        {
            return "1 = 1";
        }

        _ = command.Parameters.AddWithValue("$tenantId", scope.TenantId);
        _ = command.Parameters.AddWithValue("$includeUntenanted", scope.IncludeUntenanted ? 1 : 0);
        _ = command.Parameters.AddWithValue("$userId", (object?)scope.UserId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$appId", (object?)scope.AppId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$isTenantAdmin", scope.IsTenantAdmin ? 1 : 0);
        _ = command.Parameters.AddWithValue("$tenantPublished", Visibility.TenantPublished.ToString());
        _ = command.Parameters.AddWithValue(
            "$grants",
            JsonSerializer.Serialize(
                scope.UserId is null ? [] : (IEnumerable<string>)scope.GrantedThreadIds,
                JsonOptions
            )
        );

        const string GrantClause = "($userId IS NOT NULL AND t.thread_id IN (SELECT value FROM json_each($grants)))";
        return $"""
            ( ( t.tenant_id = $tenantId
                AND ( $isTenantAdmin = 1
                      OR ($userId IS NOT NULL AND t.owner_user_id = $userId)
                      OR ($userId IS NULL AND $appId IS NOT NULL AND t.owner_app_id = $appId)
                      OR ($userId IS NOT NULL AND t.visibility = $tenantPublished)
                      OR {GrantClause} ) )
              OR ( $includeUntenanted = 1 AND t.tenant_id IS NULL ) )
            """;
    }

    private static async Task<List<string>> ReadThreadIdsAsync(SqliteCommand command, CancellationToken ct)
    {
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    private static async Task<List<ListingPageRow>> ReadListingPageAsync(SqliteCommand command, CancellationToken ct)
    {
        var rows = new List<ListingPageRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(
                new ListingPageRow(
                    reader.GetString(0),
                    reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    ParseVisibility(reader.IsDBNull(5) ? null : reader.GetString(5))
                )
            );
        }

        return rows;
    }

    /// <summary>
    /// Pages a Created listing. <paramref name="keyQuery"/> selects <see cref="CreatedKeyColumns"/> for
    /// every admitted row; the page is chosen from those keys with the shared
    /// <see cref="ConversationListOptions.Order"/>, and only the page's metadata is then read and
    /// deserialized. Both reads run in the query's transaction, so they see one snapshot.
    /// </summary>
    private static async Task<IReadOnlyList<ThreadMetadata>> ReadCreatedPageAsync(
        SqliteCommand keyQuery,
        ConversationListOptions listOptions,
        int limit,
        int offset,
        CancellationToken ct
    )
    {
        var keys = new List<ThreadMetadata>();
        await using (var reader = await keyQuery.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                keys.Add(new ThreadMetadata { ThreadId = reader.GetString(0), LastUpdated = reader.GetInt64(1) });
            }
        }

        var page = listOptions.Order(keys).Skip(offset).Take(limit).Select(key => key.ThreadId).ToList();
        if (page.Count == 0)
        {
            return [];
        }

        return await ReadMetadataPageAsync(keyQuery.Connection!, keyQuery.Transaction!, page, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ThreadMetadata>> ReadMetadataPageAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string> page,
        CancellationToken ct
    )
    {
        if (page.Count == 0)
        {
            return [];
        }

        using var load = connection.CreateCommand();
        load.Transaction = transaction;
        load.CommandText = $"""
            SELECT {MetadataColumns}
            FROM thread_metadata
            WHERE thread_id IN (SELECT value FROM json_each($ids));
            """;
        _ = load.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(page, JsonOptions));
        var byId = new Dictionary<string, ThreadMetadata>(StringComparer.Ordinal);
        await using (var reader = await load.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var metadata = ReadMetadata(reader);
                byId[metadata.ThreadId] = metadata;
            }
        }

        return [.. page.Select(id => byId[id])];
    }

    private static async Task<
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>>
    > ReadListingPropertiesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<ListingPageRow> page,
        IReadOnlySet<string> propertyKeys,
        CancellationToken ct
    )
    {
        if (page.Count == 0 || propertyKeys.Count == 0)
        {
            return new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal);
        }

        var wantsParent = propertyKeys.Contains(ConversationRelationKeys.SubAgentParentThreadId);
        var jsonKeys = new HashSet<string>(propertyKeys, StringComparer.Ordinal);
        _ = jsonKeys.Remove(ConversationRelationKeys.SubAgentParentThreadId);
        var selectColumns =
            jsonKeys.Count == 0 ? "thread_id, subagent_parent_thread_id"
            : wantsParent ? "thread_id, metadata_json, subagent_parent_thread_id"
            : "thread_id, metadata_json";

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT {selectColumns}
            FROM thread_metadata
            WHERE thread_id IN (SELECT value FROM json_each($ids));
            """;
        _ = command.Parameters.AddWithValue(
            "$ids",
            JsonSerializer.Serialize(page.Select(row => row.ThreadId), JsonOptions)
        );

        var byId = new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var values =
                jsonKeys.Count == 0
                    ? new Dictionary<string, string?>(StringComparer.Ordinal)
                    : ProjectListingProperties(reader.IsDBNull(1) ? null : reader.GetString(1), jsonKeys);
            if (wantsParent)
            {
                var parentOrdinal = jsonKeys.Count == 0 ? 1 : 2;
                if (!reader.IsDBNull(parentOrdinal))
                {
                    values[ConversationRelationKeys.SubAgentParentThreadId] = reader.GetString(parentOrdinal);
                }
            }

            byId[reader.GetString(0)] = values;
        }

        return byId;
    }

    private static Dictionary<string, string?> ProjectListingProperties(
        string? metadataJson,
        IReadOnlySet<string> propertyKeys
    )
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(metadataJson))
        {
            return values;
        }

        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            if (
                document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object
            )
            {
                return values;
            }

            foreach (var property in properties.EnumerateObject())
            {
                if (propertyKeys.Contains(property.Name))
                {
                    values[property.Name] = property.Value.ToString();
                }
            }
        }
        catch (JsonException)
        {
            // Matches full SQLite metadata reads: corrupt extension JSON contributes no properties.
        }

        return values;
    }

    /// <summary>
    /// The SQL <c>WHERE</c> conjunct that removes every excluded thread-id prefix, with each prefix
    /// bound as a parameter. Returns the literal <c>1 = 1</c> when nothing is excluded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The comparison is <c>substr(id, 1, length($p)) &lt;&gt; $p</c> rather than
    /// <c>id NOT LIKE $p || '%'</c> on purpose. <c>LIKE</c> would treat <c>%</c> and <c>_</c> inside
    /// a caller-supplied prefix as wildcards, so a prefix containing either would silently exclude
    /// more rows than it names, and the <c>ESCAPE</c> clause needed to prevent that means escaping
    /// the prefix in C# - a step that is easy to omit and impossible to notice, because the query
    /// still succeeds and just returns the wrong set. <c>substr</c> needs no escaping at all and is
    /// a byte-for-byte prefix comparison, which is the same <see cref="StringComparison.Ordinal"/>
    /// test <see cref="ConversationListOptions.Admits"/> performs in memory.
    /// </para>
    /// <para>
    /// An empty prefix is skipped, matching <see cref="ConversationListOptions.Admits"/>: SQL would
    /// read it as "exclude everything" and hand back an empty listing, which is the worst available
    /// reading of a blank configuration entry.
    /// </para>
    /// </remarks>
    /// <param name="command">The command the prefix parameters are bound to.</param>
    /// <param name="options">The resolved (never null) listing options.</param>
    /// <param name="threadIdColumn">
    /// How the thread-id column is spelled in this statement (aliased or not).
    /// </param>
    private static string BuildPrefixExclusionClause(
        SqliteCommand command,
        ConversationListOptions options,
        string threadIdColumn
    )
    {
        var conjuncts = new List<string>();
        var index = 0;

        foreach (var prefix in options.ExcludedThreadIdPrefixes)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                continue;
            }

            var parameterName = FormattableString.Invariant($"$excludedPrefix{index}");
            index++;

            _ = command.Parameters.AddWithValue(parameterName, prefix);
            conjuncts.Add(
                FormattableString.Invariant($"substr({threadIdColumn}, 1, length({parameterName})) <> {parameterName}")
            );
        }

        // "1 = 1" rather than an empty string so the caller can interpolate this unconditionally and
        // the statement stays syntactically valid with nothing excluded.
        return conjuncts.Count == 0 ? "1 = 1" : string.Join(" AND ", conjuncts);
    }

    /// <summary>The SQL spelling of <see cref="ConversationListOptions.ExcludeDeleted"/>.</summary>
    /// <param name="options">The resolved (never null) listing options.</param>
    /// <param name="deletedAtColumn">How the compact <c>deleted_at</c> column is spelled.</param>
    private static string DeletedExclusionClause(ConversationListOptions options, string deletedAtColumn) =>
        options.ExcludeDeleted ? FormattableString.Invariant($"{deletedAtColumn} IS NULL") : "1 = 1";

    /// <inheritdoc />
    public async Task<int> StampUnownedThreadsAsync(string quarantineTenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(quarantineTenantId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE thread_metadata SET tenant_id = $tenantId WHERE tenant_id IS NULL;";
        _ = command.Parameters.AddWithValue("$tenantId", quarantineTenantId);

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListThreadIdsByTenantAsync(
        string tenantId,
        IReadOnlyCollection<string>? threadIds,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        var restriction = BuildThreadIdRestriction(command, threadIds);
        command.CommandText = FormattableString.Invariant(
            $"SELECT thread_id FROM thread_metadata WHERE tenant_id = $tenantId{restriction} ORDER BY thread_id;"
        );
        _ = command.Parameters.AddWithValue("$tenantId", tenantId);

        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <inheritdoc />
    public async Task<int> AdoptThreadsAsync(
        string fromTenantId,
        string toTenantId,
        string? ownerUserId,
        IReadOnlyCollection<string>? threadIds,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fromTenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(toTenantId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        var restriction = BuildThreadIdRestriction(command, threadIds);

        // Selecting on the SOURCE tenant is what makes a repeated call idempotent: a row already
        // adopted into a real tenant no longer matches, so it is never re-stamped. COALESCE keeps
        // an owner already assigned when the second call names none.
        command.CommandText = FormattableString.Invariant(
            $"""
            UPDATE thread_metadata
               SET tenant_id = $toTenantId,
                   owner_user_id = COALESCE($ownerUserId, owner_user_id)
             WHERE tenant_id = $fromTenantId{restriction};
            """
        );
        _ = command.Parameters.AddWithValue("$fromTenantId", fromTenantId);
        _ = command.Parameters.AddWithValue("$toTenantId", toTenantId);
        _ = command.Parameters.AddWithValue("$ownerUserId", (object?)ownerUserId ?? DBNull.Value);

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the optional <c>AND thread_id IN (...)</c> restriction and binds its parameters.
    /// Returns an empty string when the caller named no ids, which means "every eligible row".
    /// </summary>
    private static string BuildThreadIdRestriction(SqliteCommand command, IReadOnlyCollection<string>? threadIds)
    {
        if (threadIds is null)
        {
            return string.Empty;
        }

        if (threadIds.Count == 0)
        {
            // An explicitly EMPTY list means "these zero resources", not "all of them". Returning
            // the unrestricted form here would turn a caller's empty selection into a full adoption.
            return " AND 0";
        }

        // ONE json parameter, not one per id. An adoption naming a large thread set - which a
        // legacy-tenant migration, the exact operation this helper exists for, routinely does -
        // would otherwise exceed SQLITE_MAX_VARIABLE_NUMBER and fail the whole batch rather than
        // adopt fewer rows.
        _ = command.Parameters.AddWithValue("$threadIds", JsonSerializer.Serialize(threadIds, JsonOptions));

        return " AND thread_id IN (SELECT value FROM json_each($threadIds))";
    }

    /// <inheritdoc />
    public async Task UpsertRunLedgerAsync(RunLedgerEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        var inputIdsJson = JsonSerializer.Serialize(entry.InputIds, JsonOptions);

        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO run_ledger (run_id, thread_id, status, input_ids, created_at, updated_at)
            VALUES ($run_id, $thread_id, $status, $input_ids, $created_at, $updated_at)
            ON CONFLICT(run_id) DO UPDATE SET
                thread_id = excluded.thread_id,
                status = excluded.status,
                input_ids = excluded.input_ids,
                created_at = excluded.created_at,
                updated_at = excluded.updated_at;
            """;

        _ = command.Parameters.AddWithValue("$run_id", entry.RunId);
        _ = command.Parameters.AddWithValue("$thread_id", entry.ThreadId);
        _ = command.Parameters.AddWithValue("$status", entry.Status.ToString());
        _ = command.Parameters.AddWithValue("$input_ids", inputIdsJson);
        _ = command.Parameters.AddWithValue("$created_at", entry.CreatedAt.ToUnixTimeMilliseconds());
        _ = command.Parameters.AddWithValue("$updated_at", entry.UpdatedAt.ToUnixTimeMilliseconds());

        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RunLedgerEntry?> LoadRunLedgerAsync(string runId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT run_id, thread_id, status, input_ids, created_at, updated_at
            FROM run_ledger
            WHERE run_id = $run_id;
            """;
        _ = command.Parameters.AddWithValue("$run_id", runId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return !await reader.ReadAsync(ct).ConfigureAwait(false) ? null : ReadRunLedgerEntry(reader);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RunLedgerEntry>> ListRunLedgerAsync(string threadId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT run_id, thread_id, status, input_ids, created_at, updated_at
            FROM run_ledger
            WHERE thread_id = $thread_id
            ORDER BY created_at DESC;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);

        var entries = new List<RunLedgerEntry>();

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            entries.Add(ReadRunLedgerEntry(reader));
        }

        return entries;
    }

    /// <inheritdoc />
    public async Task RecordAcceptedInputAsync(
        string threadId,
        string inputId,
        DateTimeOffset acceptedAt,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(inputId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO accepted_inputs (thread_id, input_id, accepted_at)
            VALUES ($thread_id, $input_id, $accepted_at)
            ON CONFLICT(thread_id, input_id) DO UPDATE SET
                accepted_at = excluded.accepted_at;
            """;

        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$input_id", inputId);
        _ = command.Parameters.AddWithValue("$accepted_at", acceptedAt.ToUnixTimeMilliseconds());

        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> TryReserveAcceptedInputAsync(
        string threadId,
        string inputId,
        DateTimeOffset acceptedAt,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(inputId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        // DO NOTHING (rather than the upsert above) is what makes this a reservation: the PRIMARY KEY on
        // (thread_id, input_id) decides the winner inside SQLite, and the affected-row count reports the
        // decision back. No read-then-write, so no window for a second caller to slip through.
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO accepted_inputs (thread_id, input_id, accepted_at)
            VALUES ($thread_id, $input_id, $accepted_at)
            ON CONFLICT(thread_id, input_id) DO NOTHING;
            """;

        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$input_id", inputId);
        _ = command.Parameters.AddWithValue("$accepted_at", acceptedAt.ToUnixTimeMilliseconds());

        var rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return rows == 1;
    }

    /// <inheritdoc />
    public async Task RemoveAcceptedInputAsync(string threadId, string inputId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(inputId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM accepted_inputs WHERE thread_id = $thread_id AND input_id = $input_id;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$input_id", inputId);

        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> ListAcceptedInputIdsAsync(string threadId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT input_id FROM accepted_inputs WHERE thread_id = $thread_id;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);

        var inputIds = new HashSet<string>();

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            _ = inputIds.Add(reader.GetString(0));
        }

        return inputIds;
    }

    /// <inheritdoc />
    public async Task<InputAcceptance?> TryReserveAcceptanceAsync(
        InputAcceptance acceptance,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(acceptance);
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        while (true)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO input_acceptances (
                    thread_id, input_id, accepted_at, state, spawning_suppressed, idempotency_honored, reservation_id)
                VALUES ($thread_id, $input_id, $accepted_at, $state, $suppressed, $honored, $reservation_id)
                ON CONFLICT(thread_id, input_id) DO NOTHING;
                """;
            BindAcceptance(command, acceptance);
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            {
                return null;
            }

            var existing = await ReadAcceptanceAsync(connection, acceptance.ThreadId, acceptance.InputId, ct)
                .ConfigureAwait(false);
            if (existing != null)
            {
                return existing;
            }
        }
    }

    /// <inheritdoc />
    public async Task<InputAcceptance?> GetAcceptanceAsync(
        string threadId,
        string inputId,
        CancellationToken ct = default
    )
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);
        return await ReadAcceptanceAsync(connection, threadId, inputId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> TryRecordOutcomeAsync(InputAcceptance acceptance, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(acceptance);
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE input_acceptances
            SET accepted_at = $accepted_at, state = $state, spawning_suppressed = $suppressed,
                idempotency_honored = $honored
            WHERE thread_id = $thread_id AND input_id = $input_id AND reservation_id = $reservation_id;
            """;
        BindAcceptance(command, acceptance);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async Task<bool> TryReleaseAcceptanceAsync(
        string threadId,
        string inputId,
        Guid reservationId,
        CancellationToken ct = default
    )
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM input_acceptances
            WHERE thread_id = $thread_id AND input_id = $input_id AND reservation_id = $reservation_id;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$input_id", inputId);
        _ = command.Parameters.AddWithValue("$reservation_id", reservationId.ToString("N"));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private static void BindAcceptance(SqliteCommand command, InputAcceptance acceptance)
    {
        _ = command.Parameters.AddWithValue("$thread_id", acceptance.ThreadId);
        _ = command.Parameters.AddWithValue("$input_id", acceptance.InputId);
        _ = command.Parameters.AddWithValue("$accepted_at", acceptance.AcceptedAt.ToUnixTimeMilliseconds());
        _ = command.Parameters.AddWithValue("$state", acceptance.State.ToString());
        _ = command.Parameters.AddWithValue("$suppressed", acceptance.SpawningSuppressed ? 1 : 0);
        _ = command.Parameters.AddWithValue("$honored", acceptance.IdempotencyHonored ? 1 : 0);
        _ = command.Parameters.AddWithValue("$reservation_id", acceptance.ReservationId.ToString("N"));
    }

    private static async Task<InputAcceptance?> ReadAcceptanceAsync(
        SqliteConnection connection,
        string threadId,
        string inputId,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT accepted_at, state, spawning_suppressed, idempotency_honored, reservation_id
            FROM input_acceptances
            WHERE thread_id = $thread_id AND input_id = $input_id;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$input_id", inputId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new InputAcceptance(
            threadId,
            inputId,
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
            Enum.Parse<InputAcceptanceState>(reader.GetString(1)),
            reader.GetInt64(2) != 0,
            reader.GetInt64(3) != 0,
            Guid.Parse(reader.GetString(4))
        );
    }

    /// <inheritdoc />
    public async Task RecordRunStartedAsync(RunLifecycleState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        RunLifecycleGuards.ValidateStart(state);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // The WHERE clause on the upsert is what refuses to resurrect a terminal run: the insert
        // conflicts, the update matches no row, and the affected count comes back zero.
        command.CommandText = """
            INSERT INTO run_lifecycle (
                run_id, thread_id, generation_id, parent_run_id, parent_thread_id,
                spawning_tool_call_id, sub_agent_id, cause_kind, cause_tool_call_id,
                phase, outcome, turn_count, started_at, updated_at, terminal_at)
            VALUES (
                $run_id, $thread_id, $generation_id, $parent_run_id, $parent_thread_id,
                $spawning_tool_call_id, $sub_agent_id, $cause_kind, $cause_tool_call_id,
                $phase, NULL, $turn_count, $started_at, $started_at, NULL)
            ON CONFLICT(run_id) DO UPDATE SET
                thread_id = excluded.thread_id,
                generation_id = excluded.generation_id,
                parent_run_id = excluded.parent_run_id,
                parent_thread_id = excluded.parent_thread_id,
                spawning_tool_call_id = excluded.spawning_tool_call_id,
                sub_agent_id = excluded.sub_agent_id,
                cause_kind = excluded.cause_kind,
                cause_tool_call_id = excluded.cause_tool_call_id,
                started_at = excluded.started_at,
                updated_at = excluded.updated_at
            WHERE run_lifecycle.phase = $running;
            """;

        _ = command.Parameters.AddWithValue("$run_id", state.RunId);
        _ = command.Parameters.AddWithValue("$thread_id", state.ThreadId);
        _ = command.Parameters.AddWithValue("$generation_id", state.GenerationId);
        _ = command.Parameters.AddWithValue("$parent_run_id", (object?)state.ParentRunId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$parent_thread_id", (object?)state.ParentThreadId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue(
            "$spawning_tool_call_id",
            (object?)state.SpawningToolCallId ?? DBNull.Value
        );
        _ = command.Parameters.AddWithValue("$sub_agent_id", (object?)state.SubAgentId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$cause_kind", state.CauseKind);
        _ = command.Parameters.AddWithValue("$cause_tool_call_id", (object?)state.CauseToolCallId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$phase", nameof(RunLifecyclePhase.Running));
        _ = command.Parameters.AddWithValue("$running", nameof(RunLifecyclePhase.Running));
        _ = command.Parameters.AddWithValue("$turn_count", state.TurnCount);
        _ = command.Parameters.AddWithValue("$started_at", state.StartedAt.ToUnixTimeMilliseconds());

        var affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (affected == 0)
        {
            throw new InvalidOperationException(
                $"Run '{state.RunId}' already reached a terminal boundary; it cannot be restarted."
            );
        }
    }

    /// <inheritdoc />
    public async Task<RunLifecycleState?> LoadRunLifecycleAsync(string runId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = $"{RunLifecycleSelectSql} WHERE run_id = $run_id;";
        _ = command.Parameters.AddWithValue("$run_id", runId);

        RunLifecycleState? state = null;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                state = ReadRunLifecycle(reader);
            }
        }

        if (state == null)
        {
            return null;
        }

        var deferrals = await LoadDeferredCallsAsync(connection, [state.RunId], ct).ConfigureAwait(false);
        return Attach(state, deferrals);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RunLifecycleState>> ListRunLifecycleAsync(
        string threadId,
        CancellationToken ct = default
    ) => ListRunLifecycleCoreAsync(threadId, runningOnly: false, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<RunLifecycleState>> ListNonTerminalRunsAsync(
        string threadId,
        CancellationToken ct = default
    ) => ListRunLifecycleCoreAsync(threadId, runningOnly: true, ct);

    /// <inheritdoc />
    public async Task<bool> TryMarkRunTerminalAsync(
        string runId,
        string outcome,
        int turnCount,
        DateTimeOffset terminalAt,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(runId);
        ArgumentException.ThrowIfNullOrEmpty(outcome);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // One conditional UPDATE, not a read followed by a write: the phase predicate is what makes
        // exactly one of two concurrent terminalizations see a row count of 1.
        command.CommandText = """
            UPDATE run_lifecycle
            SET phase = $terminal,
                outcome = $outcome,
                turn_count = $turn_count,
                terminal_at = $terminal_at,
                updated_at = $terminal_at
            WHERE run_id = $run_id AND phase = $running;
            """;

        _ = command.Parameters.AddWithValue("$terminal", nameof(RunLifecyclePhase.Terminal));
        _ = command.Parameters.AddWithValue("$running", nameof(RunLifecyclePhase.Running));
        _ = command.Parameters.AddWithValue("$outcome", outcome);
        _ = command.Parameters.AddWithValue("$turn_count", turnCount);
        _ = command.Parameters.AddWithValue("$terminal_at", terminalAt.ToUnixTimeMilliseconds());
        _ = command.Parameters.AddWithValue("$run_id", runId);

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async Task<DeferredToolCallRecord> RecordDeferredToolCallAsync(
        string runId,
        DeferredToolCallRecord record,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(runId);
        ArgumentNullException.ThrowIfNull(record);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var transaction = connection.BeginTransaction();
        try
        {
            var threadId =
                await ReadScalarStringAsync(
                        connection,
                        transaction,
                        "SELECT thread_id FROM run_lifecycle WHERE run_id = $run_id;",
                        [("$run_id", runId)],
                        ct
                    )
                    .ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"Run '{runId}' was never recorded as started; cannot record deferral " + $"'{record.ToolCallId}'."
                );

            var existing = await LoadDeferredCallAsync(connection, transaction, threadId, record.ToolCallId, ct)
                .ConfigureAwait(false);
            if (existing != null)
            {
                transaction.Commit();
                return existing;
            }

            using var countCommand = connection.CreateCommand();
            countCommand.Transaction = transaction;
            countCommand.CommandText = "SELECT COUNT(*) FROM run_deferred_calls WHERE run_id = $run_id;";
            _ = countCommand.Parameters.AddWithValue("$run_id", runId);
            var ordinal =
                Convert.ToInt32(
                    await countCommand.ExecuteScalarAsync(ct).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture
                ) + 1;

            using var insertCommand = connection.CreateCommand();
            insertCommand.Transaction = transaction;
            insertCommand.CommandText = """
                INSERT INTO run_deferred_calls (
                    thread_id, tool_call_id, run_id, tool_name, generation_id, ordinal,
                    deferred_at, resolved_at, resolution_fingerprint, child_run_id)
                VALUES (
                    $thread_id, $tool_call_id, $run_id, $tool_name, $generation_id, $ordinal,
                    $deferred_at, NULL, NULL, NULL);
                """;
            _ = insertCommand.Parameters.AddWithValue("$thread_id", threadId);
            _ = insertCommand.Parameters.AddWithValue("$tool_call_id", record.ToolCallId);
            _ = insertCommand.Parameters.AddWithValue("$run_id", runId);
            _ = insertCommand.Parameters.AddWithValue("$tool_name", record.ToolName);
            _ = insertCommand.Parameters.AddWithValue("$generation_id", (object?)record.GenerationId ?? DBNull.Value);
            _ = insertCommand.Parameters.AddWithValue("$ordinal", ordinal);
            _ = insertCommand.Parameters.AddWithValue("$deferred_at", record.DeferredAt.ToUnixTimeMilliseconds());
            _ = await insertCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await TouchRunAsync(connection, transaction, runId, record.DeferredAt, ct).ConfigureAwait(false);

            transaction.Commit();
            return record with { Ordinal = ordinal };
        }
        catch
        {
            RollbackQuietly(transaction);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<DeferredResolutionOutcome> TryResolveDeferredToolCallAsync(
        string threadId,
        string toolCallId,
        string resolutionFingerprint,
        string? childRunId,
        DateTimeOffset resolvedAt,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(toolCallId);
        ArgumentException.ThrowIfNullOrEmpty(resolutionFingerprint);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var transaction = connection.BeginTransaction();
        try
        {
            using var updateCommand = connection.CreateCommand();
            updateCommand.Transaction = transaction;

            // `resolved_at IS NULL` is the guard: a second resolution updates nothing and falls
            // through to the read below, which decides whether it was a retry or a disagreement.
            updateCommand.CommandText = """
                UPDATE run_deferred_calls
                SET resolved_at = $resolved_at,
                    resolution_fingerprint = $fingerprint,
                    child_run_id = $child_run_id
                WHERE thread_id = $thread_id
                  AND tool_call_id = $tool_call_id
                  AND resolved_at IS NULL;
                """;
            _ = updateCommand.Parameters.AddWithValue("$resolved_at", resolvedAt.ToUnixTimeMilliseconds());
            _ = updateCommand.Parameters.AddWithValue("$fingerprint", resolutionFingerprint);
            _ = updateCommand.Parameters.AddWithValue("$child_run_id", (object?)childRunId ?? DBNull.Value);
            _ = updateCommand.Parameters.AddWithValue("$thread_id", threadId);
            _ = updateCommand.Parameters.AddWithValue("$tool_call_id", toolCallId);

            DeferredResolutionOutcome outcome;
            if (await updateCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            {
                var owningRunId = await ReadScalarStringAsync(
                        connection,
                        transaction,
                        """
                        SELECT run_id FROM run_deferred_calls
                        WHERE thread_id = $thread_id AND tool_call_id = $tool_call_id;
                        """,
                        [("$thread_id", threadId), ("$tool_call_id", toolCallId)],
                        ct
                    )
                    .ConfigureAwait(false);
                if (owningRunId != null)
                {
                    await TouchRunAsync(connection, transaction, owningRunId, resolvedAt, ct).ConfigureAwait(false);
                }

                outcome = DeferredResolutionOutcome.Resolved;
            }
            else
            {
                var committed = await LoadDeferredCallAsync(connection, transaction, threadId, toolCallId, ct)
                    .ConfigureAwait(false);

                outcome =
                    committed == null ? DeferredResolutionOutcome.NotFound
                    : string.Equals(committed.ResolutionFingerprint, resolutionFingerprint, StringComparison.Ordinal)
                        ? DeferredResolutionOutcome.Duplicate
                    : DeferredResolutionOutcome.Conflict;
            }

            transaction.Commit();
            return outcome;
        }
        catch
        {
            RollbackQuietly(transaction);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<string?> AttachDeferredChildRunAsync(
        string threadId,
        string toolCallId,
        string childRunId,
        DateTimeOffset attachedAt,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentNullException.ThrowIfNull(toolCallId);
        ArgumentException.ThrowIfNullOrEmpty(childRunId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);

        using var transaction = connection.BeginTransaction();
        try
        {
            using var updateCommand = connection.CreateCommand();
            updateCommand.Transaction = transaction;

            // The two guards are the whole contract: `resolved_at IS NOT NULL` refuses to name a
            // continuation for a result that has not arrived, and `child_run_id IS NULL` refuses to
            // displace one that is already named. A no-op update falls through to the read below,
            // which reports whichever name stands.
            updateCommand.CommandText = """
                UPDATE run_deferred_calls
                SET child_run_id = $child_run_id
                WHERE thread_id = $thread_id
                  AND tool_call_id = $tool_call_id
                  AND resolved_at IS NOT NULL
                  AND child_run_id IS NULL;
                """;
            _ = updateCommand.Parameters.AddWithValue("$child_run_id", childRunId);
            _ = updateCommand.Parameters.AddWithValue("$thread_id", threadId);
            _ = updateCommand.Parameters.AddWithValue("$tool_call_id", toolCallId);

            string? standing;
            if (await updateCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            {
                var owningRunId = await ReadScalarStringAsync(
                        connection,
                        transaction,
                        """
                        SELECT run_id FROM run_deferred_calls
                        WHERE thread_id = $thread_id AND tool_call_id = $tool_call_id;
                        """,
                        [("$thread_id", threadId), ("$tool_call_id", toolCallId)],
                        ct
                    )
                    .ConfigureAwait(false);
                if (owningRunId != null)
                {
                    await TouchRunAsync(connection, transaction, owningRunId, attachedAt, ct).ConfigureAwait(false);
                }

                standing = childRunId;
            }
            else
            {
                var committed = await LoadDeferredCallAsync(connection, transaction, threadId, toolCallId, ct)
                    .ConfigureAwait(false);

                standing =
                    committed == null
                        ? null
                        : RunLifecycleGuards.ClassifyChildRunAttach(committed, childRunId).Standing;
            }

            transaction.Commit();
            return standing;
        }
        catch
        {
            RollbackQuietly(transaction);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // The locks are not disposed: disposing a SemaphoreSlim orphans its queued waiters.

        if (_ownsFactory)
        {
            await _connectionFactory.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (_schemaInitialized)
        {
            return;
        }

        await _schemaLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_schemaInitialized)
            {
                return;
            }

            await SqliteSchemaInitializer.InitializeSchemaAsync(_connectionFactory, ct).ConfigureAwait(false);
            await BackfillListingColumnsAsync(ct).ConfigureAwait(false);
            _schemaInitialized = true;
        }
        finally
        {
            _ = _schemaLock.Release();
        }
    }

    private static async Task<int> ReadUsageSchemaVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string threadId,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT schema_version
            FROM conversation_usage_state
            WHERE thread_id = $thread_id;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull ? 0 : Convert.ToInt32(result);
    }

    private static async Task UpsertUsageStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ConversationUsageAggregate aggregate,
        string? aggregateJson,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO conversation_usage_state (
                thread_id, schema_version, folded_revision, completeness, aggregate_json)
            VALUES ($thread_id, $schema_version, $folded_revision, $completeness, $aggregate_json)
            ON CONFLICT(thread_id) DO UPDATE SET
                schema_version = MAX(conversation_usage_state.schema_version, excluded.schema_version),
                folded_revision = MAX(conversation_usage_state.folded_revision, excluded.folded_revision),
                completeness = MAX(conversation_usage_state.completeness, excluded.completeness),
                aggregate_json = CASE
                    WHEN excluded.aggregate_json IS NULL THEN NULL
                    WHEN excluded.folded_revision < conversation_usage_state.folded_revision
                        THEN conversation_usage_state.aggregate_json
                    ELSE excluded.aggregate_json
                END;
            """;
        _ = command.Parameters.AddWithValue("$thread_id", aggregate.RootConversationId);
        _ = command.Parameters.AddWithValue("$schema_version", aggregate.SchemaVersion);
        _ = command.Parameters.AddWithValue("$folded_revision", aggregate.FoldedRevision);
        _ = command.Parameters.AddWithValue("$completeness", (int)aggregate.Completeness);
        _ = command.Parameters.AddWithValue("$aggregate_json", (object?)aggregateJson ?? DBNull.Value);
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> HasUsageRecordsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string threadId,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1
                FROM conversation_usage_records
                WHERE thread_id = $thread_id);
            """;
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
    }

    private static async Task UpsertUsageRecordsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string threadId,
        IReadOnlyList<UsageRecord> records,
        CancellationToken ct
    )
    {
        foreach (var record in records)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO conversation_usage_records (
                    thread_id, provider_attempt_id, revision, occurred_at_utc_ticks, record_json)
                VALUES ($thread_id, $provider_attempt_id, $revision, $occurred_at_utc_ticks, $record_json)
                ON CONFLICT(thread_id, provider_attempt_id) DO UPDATE SET
                    revision = MAX(conversation_usage_records.revision, excluded.revision),
                    occurred_at_utc_ticks = CASE
                        WHEN conversation_usage_records.occurred_at_utc_ticks IS NULL
                            THEN excluded.occurred_at_utc_ticks
                        WHEN excluded.occurred_at_utc_ticks IS NULL
                            THEN conversation_usage_records.occurred_at_utc_ticks
                        ELSE MIN(
                            conversation_usage_records.occurred_at_utc_ticks,
                            excluded.occurred_at_utc_ticks)
                    END,
                    record_json = CASE
                        WHEN excluded.revision >= conversation_usage_records.revision
                            THEN excluded.record_json
                        ELSE conversation_usage_records.record_json
                    END;
                """;
            _ = command.Parameters.AddWithValue("$thread_id", threadId);
            _ = command.Parameters.AddWithValue("$provider_attempt_id", record.ProviderAttemptId);
            _ = command.Parameters.AddWithValue("$revision", record.Revision);
            _ = command.Parameters.AddWithValue(
                "$occurred_at_utc_ticks",
                record.OccurredAtUtc is { } occurredAt ? occurredAt.UtcTicks : DBNull.Value
            );
            _ = command.Parameters.AddWithValue("$record_json", JsonSerializer.Serialize(record));
            _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static UsageCompleteness ReadUsageCompleteness(int value, string threadId)
    {
        if (!Enum.IsDefined(typeof(UsageCompleteness), value))
        {
            throw new InvalidDataException(
                $"Usage for thread '{threadId}' has unrecognized completeness value {value}."
            );
        }

        return (UsageCompleteness)value;
    }

    private static UsageRecord DeserializeUsageRecord(string json, string threadId, string providerAttemptId)
    {
        try
        {
            return JsonSerializer.Deserialize<UsageRecord>(json)
                ?? throw new JsonException("The usage record was JSON null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Usage record '{providerAttemptId}' for thread '{threadId}' is corrupt.",
                ex
            );
        }
    }

    private async Task BackfillListingColumnsAsync(CancellationToken ct)
    {
        await using var connection = await _connectionFactory.GetWriteConnectionAsync(ct).ConfigureAwait(false);
        if (await ListingBackfillCompletedAsync(connection, ct).ConfigureAwait(false))
        {
            return;
        }

        _logger.LogInformation(
            "Thread metadata v7 migration started with batch size {BatchSize}",
            ListingBackfillBatchSize
        );
        var stopwatch = Stopwatch.StartNew();
        var rowsProcessed = 0;
        var recordsMoved = 0;
        var nextProgress = 1000;
        bool completed;
        do
        {
            var batch = await BackfillListingBatchAsync(connection, ct).ConfigureAwait(false);
            rowsProcessed += batch.RowsProcessed;
            recordsMoved += batch.RecordsMoved;
            completed = batch.Completed;
            if (rowsProcessed >= nextProgress && !completed)
            {
                _logger.LogInformation(
                    "Thread metadata v7 migration progress: {RowsProcessed} rows, {RecordsMoved} usage records, {ElapsedMilliseconds} ms elapsed",
                    rowsProcessed,
                    recordsMoved,
                    stopwatch.ElapsedMilliseconds
                );
                nextProgress = ((rowsProcessed / 1000) + 1) * 1000;
            }
        } while (!completed);

        stopwatch.Stop();
        _logger.LogInformation(
            "Thread metadata v7 migration completed: {RowsProcessed} rows, {RecordsMoved} usage records, {ElapsedMilliseconds} ms elapsed",
            rowsProcessed,
            recordsMoved,
            stopwatch.ElapsedMilliseconds
        );
    }

    private static async Task<bool> ListingBackfillCompletedAsync(SqliteConnection connection, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT completed_at IS NOT NULL
            FROM schema_data_migrations
            WHERE name = $name;
            """;
        _ = command.Parameters.AddWithValue("$name", ListingBackfillName);
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is not null && result is not DBNull && Convert.ToInt64(result) == 1;
    }

    private static async Task<ListingBackfillBatchResult> BackfillListingBatchAsync(
        SqliteConnection connection,
        CancellationToken ct
    )
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            var state = await ReadListingBackfillStateAsync(connection, transaction, ct).ConfigureAwait(false);
            if (state.Completed)
            {
                transaction.Commit();
                return new ListingBackfillBatchResult(0, 0, true);
            }

            var rows = await ReadListingBackfillRowsAsync(connection, transaction, state.Cursor, ct)
                .ConfigureAwait(false);
            var recordsMoved = 0;
            foreach (var row in rows)
            {
                await ApplyListingBackfillRowAsync(connection, transaction, row, ct).ConfigureAwait(false);
                recordsMoved += row.Usage.Records.Count;
            }

            var completed = rows.Count < ListingBackfillBatchSize;
            var cursor = rows.Count == 0 ? state.Cursor : rows[^1].ThreadId;
            await SaveListingBackfillStateAsync(connection, transaction, cursor, completed, ct).ConfigureAwait(false);
            transaction.Commit();
            return new ListingBackfillBatchResult(rows.Count, recordsMoved, completed);
        }
        catch
        {
            RollbackQuietly(transaction);
            throw;
        }
    }

    private static async Task<ListingBackfillState> ReadListingBackfillStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT cursor, completed_at
            FROM schema_data_migrations
            WHERE name = $name;
            """;
        _ = command.Parameters.AddWithValue("$name", ListingBackfillName);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new ListingBackfillState(reader.IsDBNull(0) ? null : reader.GetString(0), !reader.IsDBNull(1))
            : new ListingBackfillState(null, false);
    }

    private static async Task<List<ListingBackfillRow>> ReadListingBackfillRowsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? cursor,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = cursor is null
            ? $"""
                SELECT {MetadataColumns}
                FROM thread_metadata
                ORDER BY thread_id
                LIMIT $limit;
                """
            : $"""
                SELECT {MetadataColumns}
                FROM thread_metadata
                WHERE thread_id > $cursor
                ORDER BY thread_id
                LIMIT $limit;
                """;
        _ = command.Parameters.AddWithValue("$limit", ListingBackfillBatchSize);
        if (cursor is not null)
        {
            _ = command.Parameters.AddWithValue("$cursor", cursor);
        }

        var rows = new List<ListingBackfillRow>(ListingBackfillBatchSize);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var metadata = ReadMetadata(reader);
            var metadataJson = reader.IsDBNull(3) ? null : reader.GetString(3);
            rows.Add(
                new ListingBackfillRow(
                    metadata.ThreadId,
                    ListingProjectionValues.FromMetadata(metadata),
                    ParseUsageMigrationData(metadata.ThreadId, metadataJson)
                )
            );
        }

        return rows;
    }

    private static async Task ApplyListingBackfillRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ListingBackfillRow row,
        CancellationToken ct
    )
    {
        if (row.Usage.Aggregate is { } aggregate)
        {
            var aggregateJson = row.Usage.Records.Count == 0 ? JsonSerializer.Serialize(aggregate) : null;
            await UpsertUsageStateAsync(connection, transaction, aggregate, aggregateJson, ct).ConfigureAwait(false);
            await UpsertUsageRecordsAsync(connection, transaction, row.ThreadId, row.Usage.Records, ct)
                .ConfigureAwait(false);
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = row.Usage.RewriteMetadata
            ? """
                UPDATE thread_metadata
                SET metadata_json = $metadata_json,
                    deleted_at = $deleted_at,
                    forked_from_thread_id = $forked_from_thread_id,
                    subagent_parent_thread_id = $subagent_parent_thread_id
                WHERE thread_id = $thread_id;
                """
            : """
                UPDATE thread_metadata
                SET deleted_at = $deleted_at,
                    forked_from_thread_id = $forked_from_thread_id,
                    subagent_parent_thread_id = $subagent_parent_thread_id
                WHERE thread_id = $thread_id;
                """;
        _ = command.Parameters.AddWithValue("$thread_id", row.ThreadId);
        if (row.Usage.RewriteMetadata)
        {
            _ = command.Parameters.AddWithValue(
                "$metadata_json",
                (object?)row.Usage.RewrittenMetadataJson ?? DBNull.Value
            );
        }
        _ = command.Parameters.AddWithValue("$deleted_at", (object?)row.Values.DeletedAt ?? DBNull.Value);
        _ = command.Parameters.AddWithValue(
            "$forked_from_thread_id",
            (object?)row.Values.ForkedFromThreadId ?? DBNull.Value
        );
        _ = command.Parameters.AddWithValue(
            "$subagent_parent_thread_id",
            (object?)row.Values.SubAgentParentThreadId ?? DBNull.Value
        );
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static UsageMigrationData ParseUsageMigrationData(string threadId, string? metadataJson)
    {
        if (string.IsNullOrEmpty(metadataJson))
        {
            return UsageMigrationData.None;
        }

        MetadataExtensionData extensions;
        try
        {
            extensions =
                JsonSerializer.Deserialize<MetadataExtensionData>(metadataJson, JsonOptions)
                ?? throw new JsonException("The metadata document was JSON null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Thread '{threadId}' has corrupt metadata; usage migration cannot safely continue.",
                ex
            );
        }

        var properties = extensions.Properties;
        if (properties is null)
        {
            return UsageMigrationData.None;
        }

        var hasAggregate = properties.TryGetValue(ConversationUsageProjection.PropertyKey, out var aggregateValue);
        var hasRecords = properties.TryGetValue(ConversationUsageProjection.RecordsPropertyKey, out var recordsValue);
        if (!hasAggregate && !hasRecords)
        {
            return UsageMigrationData.None;
        }

        var records = hasRecords
            ? DeserializeMigrationRecords(threadId, RawUsageJson(recordsValue, threadId, "records"))
            : [];
        var aggregate = hasAggregate
            ? DeserializeMigrationAggregate(threadId, RawUsageJson(aggregateValue, threadId, "aggregate"))
            : ConversationUsageAggregate.Fold(
                threadId,
                records,
                records.Count == 0 ? 0 : records.Max(record => record.Revision)
            );

        if (!string.Equals(aggregate.RootConversationId, threadId, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Thread '{threadId}' contains usage for root '{aggregate.RootConversationId}'."
            );
        }

        _ = properties.Remove(ConversationUsageProjection.PropertyKey);
        _ = properties.Remove(ConversationUsageProjection.RecordsPropertyKey);
        return new UsageMigrationData(
            aggregate,
            records,
            JsonSerializer.Serialize(extensions, JsonOptions),
            RewriteMetadata: true
        );
    }

    private static string RawUsageJson(object? value, string threadId, string artifact)
    {
        var json = value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement element => element.GetRawText(),
            _ => null,
        };
        return json ?? throw new InvalidDataException($"Thread '{threadId}' has a corrupt usage {artifact} artifact.");
    }

    private static IReadOnlyList<UsageRecord> DeserializeMigrationRecords(string threadId, string json)
    {
        try
        {
            var records =
                JsonSerializer.Deserialize<List<UsageRecord>>(json)
                ?? throw new JsonException("The usage records artifact was JSON null.");
            return ConversationUsageProjection.MergeRecords([], records);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Thread '{threadId}' has corrupt usage records.", ex);
        }
    }

    private static ConversationUsageAggregate DeserializeMigrationAggregate(string threadId, string json)
    {
        ConversationUsageAggregate aggregate;
        try
        {
            aggregate =
                JsonSerializer.Deserialize<ConversationUsageAggregate>(json)
                ?? throw new JsonException("The usage aggregate artifact was JSON null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Thread '{threadId}' has a corrupt usage aggregate.", ex);
        }

        if (aggregate.SchemaVersion > ConversationUsageProjection.CurrentSchemaVersion)
        {
            throw new NotSupportedException(
                $"Thread '{threadId}' has usage schema version {aggregate.SchemaVersion}, which is newer than "
                    + $"version {ConversationUsageProjection.CurrentSchemaVersion} this build understands."
            );
        }

        if (!Enum.IsDefined(aggregate.Completeness))
        {
            throw new InvalidDataException(
                $"Thread '{threadId}' has an unrecognized usage completeness value " + $"{(int)aggregate.Completeness}."
            );
        }

        return aggregate;
    }

    private static async Task SaveListingBackfillStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? cursor,
        bool completed,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO schema_data_migrations (name, cursor, completed_at)
            VALUES ($name, $cursor, $completed_at)
            ON CONFLICT(name) DO UPDATE SET
                cursor = excluded.cursor,
                completed_at = excluded.completed_at;
            """;
        _ = command.Parameters.AddWithValue("$name", ListingBackfillName);
        _ = command.Parameters.AddWithValue("$cursor", (object?)cursor ?? DBNull.Value);
        _ = command.Parameters.AddWithValue(
            "$completed_at",
            completed ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : DBNull.Value
        );
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private const string MessageSelectSql = """
        SELECT id, thread_id, run_id, parent_run_id, generation_id,
               message_order_idx, timestamp, message_type, role, from_agent, message_json, seq,
               parent_message_id
        FROM messages
        """;

    private static PersistedMessage ReadMessage(SqliteDataReader reader)
    {
        var id = reader.GetString(0);

        // A row whose JSON cannot be read still loads, so its siblings, the history a fork inherits and the
        // saver's check for an already stored row keep working. Converting it throws, naming the row.
        string json;
        string? unreadable = null;
        try
        {
            json = SqliteMessageJson.Read(reader, 10, id);
        }
        catch (InvalidDataException ex)
        {
            json = string.Empty;
            unreadable = ex.Message;
        }

        return new PersistedMessage
        {
            Seq = reader.IsDBNull(11) ? null : reader.GetInt64(11),
            Id = id,
            ThreadId = reader.GetString(1),
            RunId = reader.GetString(2),
            ParentRunId = reader.IsDBNull(3) ? null : reader.GetString(3),
            GenerationId = reader.IsDBNull(4) ? null : reader.GetString(4),
            MessageOrderIdx = reader.IsDBNull(5) ? null : reader.GetInt32(5),
            Timestamp = reader.GetInt64(6),
            MessageType = reader.GetString(7),
            Role = reader.GetString(8),
            FromAgent = reader.IsDBNull(9) ? null : reader.GetString(9),
            MessageJson = json,
            UnreadableReason = unreadable,
            ParentMessageId = reader.IsDBNull(12) ? null : reader.GetString(12),
        };
    }

    private const string RunLifecycleSelectSql = """
        SELECT run_id, thread_id, generation_id, parent_run_id, parent_thread_id,
               spawning_tool_call_id, sub_agent_id, cause_kind, cause_tool_call_id,
               phase, outcome, turn_count, started_at, updated_at, terminal_at
        FROM run_lifecycle
        """;

    private const string RunDeferredCallSelectSql = """
        SELECT tool_call_id, tool_name, generation_id, ordinal,
               deferred_at, resolved_at, resolution_fingerprint, child_run_id, run_id
        FROM run_deferred_calls
        """;

    private async Task<IReadOnlyList<RunLifecycleState>> ListRunLifecycleCoreAsync(
        string threadId,
        bool runningOnly,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(threadId);

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var connection = await _connectionFactory.GetConnectionAsync(ct).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        // run_id breaks ties so two runs started in the same millisecond come back in a fixed
        // order rather than whatever order the table scan happens to produce.
        command.CommandText = runningOnly
            ? $"{RunLifecycleSelectSql} WHERE thread_id = $thread_id AND phase = $running ORDER BY started_at, run_id;"
            : $"{RunLifecycleSelectSql} WHERE thread_id = $thread_id ORDER BY started_at DESC, run_id;";
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        if (runningOnly)
        {
            _ = command.Parameters.AddWithValue("$running", nameof(RunLifecyclePhase.Running));
        }

        var states = new List<RunLifecycleState>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                states.Add(ReadRunLifecycle(reader));
            }
        }

        if (states.Count == 0)
        {
            return states;
        }

        var deferrals = await LoadDeferredCallsAsync(connection, [.. states.Select(s => s.RunId)], ct)
            .ConfigureAwait(false);

        return [.. states.Select(s => Attach(s, deferrals))];
    }

    /// <summary>
    /// Reads every deferral belonging to the given runs, grouped by run and ordered within each.
    /// </summary>
    /// <remarks>
    /// One query for the whole set rather than one per run: listing a thread's lifecycle is a
    /// read the status surfaces do often, and a per-run round trip turns it into N+1.
    /// </remarks>
    private static async Task<Dictionary<string, List<DeferredToolCallRecord>>> LoadDeferredCallsAsync(
        SqliteConnection connection,
        IReadOnlyList<string> runIds,
        CancellationToken ct
    )
    {
        var byRun = new Dictionary<string, List<DeferredToolCallRecord>>(StringComparer.Ordinal);
        if (runIds.Count == 0)
        {
            return byRun;
        }

        using var command = connection.CreateCommand();
        var placeholders = new string[runIds.Count];
        for (var i = 0; i < runIds.Count; i++)
        {
            placeholders[i] = $"$run_{i}";
            _ = command.Parameters.AddWithValue(placeholders[i], runIds[i]);
        }

        command.CommandText =
            $"{RunDeferredCallSelectSql} WHERE run_id IN ({string.Join(", ", placeholders)}) ORDER BY ordinal;";

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var runId = reader.GetString(8);
            if (!byRun.TryGetValue(runId, out var records))
            {
                records = [];
                byRun[runId] = records;
            }

            records.Add(ReadDeferredCall(reader));
        }

        return byRun;
    }

    private static async Task<DeferredToolCallRecord?> LoadDeferredCallAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string threadId,
        string toolCallId,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"{RunDeferredCallSelectSql} WHERE thread_id = $thread_id AND tool_call_id = $tool_call_id;";
        _ = command.Parameters.AddWithValue("$thread_id", threadId);
        _ = command.Parameters.AddWithValue("$tool_call_id", toolCallId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadDeferredCall(reader) : null;
    }

    private static async Task<string?> ReadScalarStringAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        IReadOnlyList<(string Name, string Value)> parameters,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            _ = command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    /// <summary>
    /// Advances a run's <c>updated_at</c> so a reader can tell a run that is still moving from one
    /// that has been sitting on an unresolved deferral since it started.
    /// </summary>
    private static async Task TouchRunAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runId,
        DateTimeOffset at,
        CancellationToken ct
    )
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE run_lifecycle SET updated_at = $updated_at WHERE run_id = $run_id;";
        _ = command.Parameters.AddWithValue("$updated_at", at.ToUnixTimeMilliseconds());
        _ = command.Parameters.AddWithValue("$run_id", runId);

        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void RollbackQuietly(SqliteTransaction transaction)
    {
        try
        {
            transaction.Rollback();
        }
        catch
        {
            // Swallow: a rollback failure (typically a connection that is already broken) must not
            // replace the original exception, which is the one the caller needs to diagnose.
        }
    }

    private static RunLifecycleState Attach(
        RunLifecycleState state,
        IReadOnlyDictionary<string, List<DeferredToolCallRecord>> deferrals
    ) => deferrals.TryGetValue(state.RunId, out var records) ? state with { DeferredToolCalls = records } : state;

    private static RunLifecycleState ReadRunLifecycle(SqliteDataReader reader) =>
        new()
        {
            RunId = reader.GetString(0),
            ThreadId = reader.GetString(1),
            GenerationId = reader.GetString(2),
            ParentRunId = reader.IsDBNull(3) ? null : reader.GetString(3),
            ParentThreadId = reader.IsDBNull(4) ? null : reader.GetString(4),
            SpawningToolCallId = reader.IsDBNull(5) ? null : reader.GetString(5),
            SubAgentId = reader.IsDBNull(6) ? null : reader.GetString(6),
            CauseKind = reader.GetString(7),
            CauseToolCallId = reader.IsDBNull(8) ? null : reader.GetString(8),
            Phase = Enum.Parse<RunLifecyclePhase>(reader.GetString(9)),
            Outcome = reader.IsDBNull(10) ? null : reader.GetString(10),
            TurnCount = reader.GetInt32(11),
            StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(12)),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(13)),
            TerminalAt = reader.IsDBNull(14) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(14)),
        };

    private static DeferredToolCallRecord ReadDeferredCall(SqliteDataReader reader) =>
        new()
        {
            ToolCallId = reader.GetString(0),
            ToolName = reader.GetString(1),
            GenerationId = reader.IsDBNull(2) ? null : reader.GetString(2),
            Ordinal = reader.GetInt32(3),
            DeferredAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
            ResolvedAt = reader.IsDBNull(5) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
            ResolutionFingerprint = reader.IsDBNull(6) ? null : reader.GetString(6),
            ChildRunId = reader.IsDBNull(7) ? null : reader.GetString(7),
        };

    private static RunLedgerEntry ReadRunLedgerEntry(SqliteDataReader reader)
    {
        var runId = reader.GetString(0);
        var threadId = reader.GetString(1);
        var status = Enum.Parse<RunStatus>(reader.GetString(2));
        var inputIds = JsonSerializer.Deserialize<List<string>>(reader.GetString(3), JsonOptions) ?? [];
        var createdAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4));
        var updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5));

        return new RunLedgerEntry(threadId, runId, status, inputIds, createdAt, updatedAt);
    }

    private static ThreadMetadata ReadMetadata(SqliteDataReader reader)
    {
        var threadId = reader.GetString(0);
        var currentRunId = reader.IsDBNull(1) ? null : reader.GetString(1);
        var lastUpdated = reader.GetInt64(2);
        var metadataJson = reader.IsDBNull(3) ? null : reader.GetString(3);

        var (sessionMappings, latestRunId, properties) = DeserializeMetadataExtensions(metadataJson);

        return new ThreadMetadata
        {
            ThreadId = threadId,
            CurrentRunId = currentRunId,
            LatestRunId = latestRunId,
            LastUpdated = lastUpdated,
            SessionMappings = sessionMappings,
            Properties = properties,
            TenantId = reader.IsDBNull(4) ? null : reader.GetString(4),
            OwnerUserId = reader.IsDBNull(5) ? null : reader.GetString(5),
            OwnerAppId = reader.IsDBNull(6) ? null : reader.GetString(6),
            Visibility = ParseVisibility(reader.IsDBNull(7) ? null : reader.GetString(7)),
        };
    }

    /// <summary>
    /// Reads the stored visibility. A null - and anything unrecognised - reads as null, which the
    /// policy treats as <see cref="Visibility.Private"/>: an unreadable value must never widen
    /// access.
    /// </summary>
    private static Visibility? ParseVisibility(string? stored) =>
        Enum.TryParse<Visibility>(stored, ignoreCase: false, out var parsed) ? parsed : null;

    private static string? SerializeMetadataExtensions(ThreadMetadata metadata)
    {
        if (metadata.SessionMappings == null && metadata.LatestRunId == null && metadata.Properties == null)
        {
            return null;
        }

        var extensionData = new MetadataExtensionData
        {
            LatestRunId = metadata.LatestRunId,
            SessionMappings = metadata.SessionMappings,
            Properties = metadata.Properties?.ToDictionary(x => x.Key, x => x.Value),
        };

        return JsonSerializer.Serialize(extensionData, JsonOptions);
    }

    private static (
        IReadOnlyDictionary<string, string>?,
        string?,
        ImmutableDictionary<string, object>?
    ) DeserializeMetadataExtensions(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return (null, null, null);
        }

        try
        {
            var data = JsonSerializer.Deserialize<MetadataExtensionData>(json, JsonOptions);
            if (data == null)
            {
                return (null, null, null);
            }

            var properties = data.Properties?.ToImmutableDictionary();
            return (data.SessionMappings, data.LatestRunId, properties);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private sealed record ListingPageRow(
        string ThreadId,
        long LastUpdated,
        string? TenantId,
        string? OwnerUserId,
        string? OwnerAppId,
        Visibility? Visibility
    );

    private sealed record ListingProjectionValues(
        long? DeletedAt,
        string? ForkedFromThreadId,
        string? SubAgentParentThreadId
    )
    {
        public static ListingProjectionValues FromMetadata(ThreadMetadata metadata)
        {
            var lineage = ConversationLineage.Read(metadata);
            var parent =
                metadata.Properties?.TryGetValue(ConversationRelationKeys.SubAgentParentThreadId, out var parentValue)
                == true
                    ? parentValue?.ToString()
                    : null;
            return new ListingProjectionValues(lineage?.DeletedAt, lineage?.ForkedFrom?.ThreadId, parent);
        }
    }

    private sealed record ListingBackfillRow(string ThreadId, ListingProjectionValues Values, UsageMigrationData Usage);

    private sealed record ListingBackfillState(string? Cursor, bool Completed);

    private sealed record ListingBackfillBatchResult(int RowsProcessed, int RecordsMoved, bool Completed);

    private sealed record UsageMigrationData(
        ConversationUsageAggregate? Aggregate,
        IReadOnlyList<UsageRecord> Records,
        string? RewrittenMetadataJson,
        bool RewriteMetadata
    )
    {
        public static UsageMigrationData None { get; } = new(null, [], null, false);
    }

    private sealed class MetadataExtensionData
    {
        public string? LatestRunId { get; set; }
        public IReadOnlyDictionary<string, string>? SessionMappings { get; set; }
        public Dictionary<string, object>? Properties { get; set; }
    }
}
