using AchieveAi.LmDotnetTools.Misc.Storage;
using CodeReviewDaemon.Sample.Persistence.Models;
using Microsoft.Data.Sqlite;

namespace Reviewd.Sample;

internal static class PrThreadBindings
{
    public static async Task<string?> GetAsync(string database, RepoIdentity repo, string prId, CancellationToken ct)
    {
        using var connection = Connection(database);
        return await new SqliteKvStore(connection).GetAsync<string>(Key(repo, prId), ct);
    }

    /// <summary>
    /// Binds <paramref name="threadId"/> unless the PR is bound already; a binding to any other conversation is kept and
    /// the call rejected. With <paramref name="unlessCleared"/>, for a conversation found by its title, a PR whose
    /// binding was ever cleared is refused in the same transaction (<see cref="RefuseIfClearedAsync"/>).
    /// </summary>
    public static async Task SetAsync(
        string database,
        RepoIdentity repo,
        string prId,
        string threadId,
        CancellationToken ct,
        bool unlessCleared = false
    )
    {
        using var connection = Connection(database);
        _ = new SqliteKvStore(connection); // creates the cache table
        using var transaction = connection.BeginTransaction();
        if (unlessCleared)
        {
            await RefuseIfClearedAsync(connection, transaction, repo, prId, ct);
        }
        await InsertIfAbsentAsync(connection, transaction, Key(repo, prId), threadId, ct);
        await RequireBoundAsync(connection, transaction, prId, Key(repo, prId), threadId, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Refuses the run when the PR's binding was cleared (<see cref="ClearedKey"/>). A run checks that before it looks a
    /// conversation up by its title, so an operator can clear the binding after the lookup: every write and the claim
    /// that rest on a title match check it again, in their own transaction, so the clear is never undone.
    /// </summary>
    public static async Task RefuseIfClearedAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        RepoIdentity repo,
        string prId,
        CancellationToken ct
    )
    {
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT 1 FROM cache WHERE key = @key";
        read.Parameters.AddWithValue("@key", ClearedKey(repo, prId));
        if (await read.ExecuteScalarAsync(ct) is not null)
        {
            throw new ReviewRunner.ReviewNotAdmittedException(
                $"PR {prId}'s binding was cleared (pr unbind-thread) after this run found a conversation by its title; "
                    + "nothing was bound or sent, and the next run starts a new conversation."
            );
        }
    }

    /// <summary>
    /// Moves the binding from <paramref name="oldThread"/> to <paramref name="newThread"/>. The compare-delete and the
    /// insert are one SQLite transaction, so a crash, a cancel or a failed write between them leaves the PR on
    /// <paramref name="oldThread"/>, never unbound: an unbound PR takes the runner's title fallback, which matches on
    /// the short repository name and can adopt another repository's conversation. As with a clear and then
    /// <see cref="SetAsync"/>, a binding that no longer names <paramref name="oldThread"/> is not removed: an absent
    /// one takes <paramref name="newThread"/>, and one naming any other conversation is kept and the move is rejected.
    /// </summary>
    public static async Task ReplaceAsync(
        string database,
        RepoIdentity repo,
        string prId,
        string oldThread,
        string newThread,
        CancellationToken ct
    )
    {
        using var connection = Connection(database);
        _ = new SqliteKvStore(connection); // creates the cache table
        using var transaction = connection.BeginTransaction();
        await ReplaceAsync(connection, transaction, repo, prId, oldThread, newThread, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// The move of <see cref="ReplaceAsync(string, RepoIdentity, string, string, string, CancellationToken)"/> inside
    /// the caller's <paramref name="transaction"/>, which commits it with the caller's own writes or rolls it back with
    /// them. A rejected move throws without undoing its delete, so the caller must not commit after it.
    /// </summary>
    public static async Task ReplaceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RepoIdentity repo,
        string prId,
        string oldThread,
        string newThread,
        CancellationToken ct
    )
    {
        _ = await DeleteExactAsync(connection, transaction, Key(repo, prId), oldThread, ct);
        await InsertIfAbsentAsync(connection, transaction, Key(repo, prId), newThread, ct);
        await RequireBoundAsync(connection, transaction, prId, Key(repo, prId), newThread, ct);
    }

    /// <summary>
    /// Removes the binding only while it still names <paramref name="threadId"/>, and says whether it did. The
    /// database must exist: a mistyped path is an error, not a new empty database. A removal also marks the PR cleared
    /// (<see cref="ClearedKey"/>) in the same transaction, so the runner starts a new conversation for it rather than
    /// take the title fallback, which matches on the short repository name and can adopt another repository's.
    /// </summary>
    public static async Task<bool> ClearAsync(
        string database,
        RepoIdentity repo,
        string prId,
        string threadId,
        CancellationToken ct
    )
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadWrite }.ToString()
        );
        await connection.OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        var removed = await DeleteExactAsync(connection, transaction, Key(repo, prId), threadId, ct) > 0;
        if (removed)
        {
            // It stays once the PR is bound again, so the runner never again adopts a conversation by its title for it.
            using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText =
                "INSERT INTO cache(key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
            mark.Parameters.AddWithValue("@key", ClearedKey(repo, prId));
            mark.Parameters.AddWithValue("@value", System.Text.Json.JsonSerializer.Serialize(threadId));
            _ = await mark.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return removed;
    }

    /// <summary>
    /// Set by <see cref="ClearAsync"/> to the conversation it cleared from the PR's binding. An operator said that
    /// conversation is gone, so the runner provisions a new one for the PR rather than adopt one by its title.
    /// </summary>
    internal static string ClearedKey(RepoIdentity repo, string prId) =>
        $"reviewd/pr-thread-cleared/{repo.NormalizedKey}/{prId}";

    /// <summary>
    /// Opens Reviewd's database, creating it if it is missing, in WAL mode. This is the only open that may create the
    /// file, so every database Reviewd makes starts in WAL. The mode is stored in the file, so on a database already
    /// in WAL (the live ones) this is a no-op.
    /// </summary>
    /// <remarks>
    /// A rollback-mode commit deletes its <c>-journal</c>. On Windows, an anti-virus scan holding that file makes the
    /// delete fail; the commit then reports a disk I/O error and leaves a hot journal that every read-only connection
    /// refuses with "attempt to write a readonly database". WAL never deletes a journal on commit.
    /// </remarks>
    internal static SqliteConnection Connection(string database)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL";
            _ = command.ExecuteScalar();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Removes the binding at key only while it still names threadId: one that moved on is left alone.
    private static async Task<int> DeleteExactAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string key,
        string threadId,
        CancellationToken ct
    )
    {
        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM cache WHERE key = @key AND value = @value";
        delete.Parameters.AddWithValue("@key", key);
        delete.Parameters.AddWithValue("@value", System.Text.Json.JsonSerializer.Serialize(threadId));
        return await delete.ExecuteNonQueryAsync(ct);
    }

    // Binds threadId at key unless a binding is there already; RequireBoundAsync then says which conversation holds it.
    private static async Task InsertIfAbsentAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string key,
        string threadId,
        CancellationToken ct
    )
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO cache(key, value) VALUES (@key, @value) ON CONFLICT(key) DO NOTHING";
        insert.Parameters.AddWithValue("@key", key);
        insert.Parameters.AddWithValue("@value", System.Text.Json.JsonSerializer.Serialize(threadId));
        _ = await insert.ExecuteNonQueryAsync(ct);
    }

    // Throws unless the binding at key names threadId: a different binding is never replaced.
    private static async Task RequireBoundAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string prId,
        string key,
        string threadId,
        CancellationToken ct
    )
    {
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT value FROM cache WHERE key = @key";
        read.Parameters.AddWithValue("@key", key);
        var existing = await read.ExecuteScalarAsync(ct) is string json
            ? System.Text.Json.JsonSerializer.Deserialize<string>(json)
            : null;
        if (existing != threadId)
        {
            throw new InvalidOperationException(
                $"PR {prId} already has conversation '{existing}'; no binding was replaced."
            );
        }
    }

    private static string Key(RepoIdentity repo, string prId) => $"reviewd/pr-thread/{repo.NormalizedKey}/{prId}";
}
