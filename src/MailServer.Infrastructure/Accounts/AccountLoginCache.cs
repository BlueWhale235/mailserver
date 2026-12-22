using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MailServer.Infrastructure;

internal sealed record AccountLoginRecord(long AccountId, string PasswordHash);

/// <summary>
/// A disposable SQLite credential cache for a single host. Administrative CLI
/// commands on that host use the same file to invalidate entries.
/// </summary>
public sealed class AccountLoginCache
{
    private const int MaximumEntries = 4096;
    private sealed record CachedLogin(long AccountId, string PasswordHash, long ExpiresAt);
    private readonly string _directory;
    private readonly SqliteConnectionStringBuilder _connection;
    private readonly ILogger<AccountLoginCache> _logger;
    private readonly bool _combinedHost;
    private volatile bool _ready;
    private long _hits, _misses, _errors, _fills;
    public long? EntryCount
    {
        get
        {
            if (!_ready) return null;
            try
            {
                using var db = LocalCacheFile.Open(_connection.ConnectionString);
                using var command = db.CreateCommand();
                command.CommandText = "SELECT count(*) FROM login_entries WHERE key <> 'generation' AND json_extract(value, '$.ExpiresAt') > $now";
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return (long?)command.ExecuteScalar();
            }
            catch (Exception error) when (LocalCacheFile.IsUnavailable(error)) { return null; }
        }
    }

    internal void Prune()
    {
        if (!_ready) return;
        try
        {
            using var gate = TryAcquireGate();
            if (gate is null || !_ready) return;
            using var db = LocalCacheFile.Open(_connection.ConnectionString);
            using var command = db.CreateCommand();
            command.CommandText = "DELETE FROM login_entries WHERE key <> 'generation' AND json_extract(value, '$.ExpiresAt') <= $now";
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }
        catch (Exception error) when (LocalCacheFile.IsUnavailable(error))
        {
            Interlocked.Increment(ref _errors);
            _logger.LogDebug(error, "Login expiry sweep skipped.");
        }
    }
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long Errors => Interlocked.Read(ref _errors);
    public long Fills => Interlocked.Read(ref _fills);

    public async Task ClearAsync(CancellationToken token)
    {
        using var gate = await LockAsync(token);
        if (!_ready) return;
        using var db = LocalCacheFile.Open(_connection.ConnectionString);
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "UPDATE login_entries SET value = CAST(value AS INTEGER) + 1 WHERE key = 'generation'; DELETE FROM login_entries WHERE key <> 'generation'";
        command.ExecuteNonQuery();
        tx.Commit();
    }

    public AccountLoginCache(IConfiguration configuration, ILogger<AccountLoginCache> logger)
        : this(configuration, logger, LocalCacheFile.DirectoryName) { }

    internal AccountLoginCache(IConfiguration configuration, ILogger<AccountLoginCache> logger, string directory)
    {
        _logger = logger;
        _directory = Path.GetFullPath(directory);
        _connection = LocalCacheFile.Connection(_directory);
        _combinedHost = configuration.GetValue("RunAll:Enabled", false);
    }

    // The settings service holds the interprocess gate while reading the committed TTL and initializing.
    internal void Start(int ttlSeconds)
    {
        _ready = false;
        try
        {
            var create = new SqliteConnectionStringBuilder(_connection.ConnectionString)
            {
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };
            using var db = LocalCacheFile.Open(create.ConnectionString);
            using (var journal = db.CreateCommand())
            {
                journal.CommandText = "PRAGMA journal_mode=WAL";
                journal.ExecuteScalar();
            }
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            EnsureSchema(command);
            command.CommandText = """
                CREATE INDEX IF NOT EXISTS login_expiry ON login_entries(json_extract(value, '$.ExpiresAt')) WHERE key <> 'generation';
                CREATE INDEX IF NOT EXISTS login_account ON login_entries(json_extract(value, '$.AccountId')) WHERE key <> 'generation';
                """;
            command.ExecuteNonQuery();
            ResetPolicy(command, ttlSeconds);
            transaction.Commit();
            _ready = true;
        }
        catch (Exception error) when (LocalCacheFile.IsUnavailable(error))
        {
            _logger.LogWarning(error, "Could not initialize the account login cache. Login will use the mail database.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _ready = false;
        using var db = new SqliteConnection(_connection.ConnectionString);
        SqliteConnection.ClearPool(db);
        return Task.CompletedTask;
    }

    internal (long? Generation, AccountLoginRecord? Account) Read(string key)
    {
        if (!_ready) return default;
        try
        {
            using var db = LocalCacheFile.Open(_connection.ConnectionString);
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT CAST(state.value AS INTEGER), entry.value
                FROM login_entries AS state
                LEFT JOIN login_entries AS entry ON entry.key = $key
                WHERE state.key = 'generation'
                """;
            command.Parameters.AddWithValue("$key", key);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return default;
            var generation = reader.GetInt64(0);
            if (!reader.IsDBNull(1)
                && JsonSerializer.Deserialize<CachedLogin>(reader.GetString(1)) is { } entry
                && entry.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            {
                Interlocked.Increment(ref _hits);
                return (generation, new AccountLoginRecord(entry.AccountId, entry.PasswordHash));
            }
            Interlocked.Increment(ref _misses);

            // A miss during a pending mutation may read the old business record.
            // Grant a refill generation only when the caller can start its DB read
            // outside that mutation. Any later mutation advances the generation.
            using var gate = TryAcquireGate();
            return gate is null ? default : (generation, null);
        }
        catch (Exception error) when (LocalCacheFile.IsUnavailable(error) || error is JsonException)
        {
            Interlocked.Increment(ref _errors);
            _logger.LogDebug(error, "Account login cache read failed.");
            return default;
        }
    }

    internal void Store(string key, long generation, AccountLoginRecord account)
    {
        if (!_ready) return;
        try
        {
            // Never refill while a business transaction that changes credentials is open.
            using var gate = TryAcquireGate();
            if (gate is null) return;
            using var db = LocalCacheFile.Open(_connection.ConnectionString);
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT ttl FROM login_policy WHERE id = 1";
            if (command.ExecuteScalar() is not long ttl || ttl <= 0) return;
            command.CommandText = """
                INSERT INTO login_entries (key, value)
                SELECT $key, $value
                FROM login_entries WHERE key = 'generation' AND CAST(value AS INTEGER) = $generation
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            var now = DateTimeOffset.UtcNow;
            command.Parameters.AddWithValue("$key", key);
            var entry = new CachedLogin(account.AccountId, account.PasswordHash,
                now.AddSeconds(ttl).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(entry));
            command.Parameters.AddWithValue("$generation", generation);
            if (command.ExecuteNonQuery() == 0) return;
            command.Parameters.Clear();
            command.CommandText = """
                DELETE FROM login_entries WHERE rowid IN (
                    SELECT rowid FROM login_entries WHERE key <> 'generation'
                    ORDER BY json_extract(value, '$.ExpiresAt'), rowid
                    LIMIT max(0, (SELECT count(*) FROM login_entries) - 1 - $limit)
                );
                """;
            command.Parameters.AddWithValue("$limit", MaximumEntries);
            command.ExecuteNonQuery();
            transaction.Commit();
            Interlocked.Increment(ref _fills);
        }
        catch (Exception error) when (LocalCacheFile.IsUnavailable(error))
        {
            Interlocked.Increment(ref _errors);
            _logger.LogDebug(error, "Account login cache refill failed.");
        }
    }

    internal Task<FileStream> LockAsync(CancellationToken cancellationToken) =>
        AcquireGateAsync(cancellationToken);

    internal async Task<FileStream?> LockForInvalidationAsync(CancellationToken cancellationToken)
    {
        if (!_combinedHost && !File.Exists(_connection.DataSource)) return null;
        return await LockAsync(cancellationToken).ConfigureAwait(false);
    }

    // Settings changes discard entries calculated with the preceding TTL.
    internal void ResetPolicyIfPresent(int ttlSeconds)
    {
        if (!File.Exists(_connection.DataSource)) return;
        using var db = LocalCacheFile.Open(_connection.ConnectionString);
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        EnsureSchema(command);
        ResetPolicy(command, ttlSeconds);
        transaction.Commit();
    }

    private static void ResetPolicy(SqliteCommand command, int ttlSeconds)
    {
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS login_policy (id INTEGER PRIMARY KEY, ttl INTEGER NOT NULL);
            INSERT OR REPLACE INTO login_policy (id, ttl) VALUES (1, $ttl);
            UPDATE login_entries SET value = CAST(value AS INTEGER) + 1 WHERE key = 'generation';
            DELETE FROM login_entries WHERE key <> 'generation';
            """;
        command.Parameters.AddWithValue("$ttl", ttlSeconds);
        command.ExecuteNonQuery();
    }

    // Call with the gate held. Commit the invalidation before changing the business
    // database, so a process crash after that commit cannot leave old credentials cached.
    internal void Invalidate(IReadOnlyList<long> accounts, IReadOnlyList<string> domains)
    {
        if (!File.Exists(_connection.DataSource)) return;
        using var db = LocalCacheFile.Open(_connection.ConnectionString);
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        EnsureSchema(command);
        command.CommandText = "UPDATE login_entries SET value = CAST(value AS INTEGER) + 1 WHERE key = 'generation'";
        command.ExecuteNonQuery();
        DeleteEntries(command, "DELETE FROM login_entries WHERE key <> 'generation' AND json_extract(value, '$.AccountId') = $id",
            SqliteType.Integer, accounts);
        DeleteEntries(command, "DELETE FROM login_entries WHERE substr(key, -length($id)) = $id",
            SqliteType.Text, domains.Select(domain => "@" + domain.TrimEnd('.').ToLowerInvariant()));
        transaction.Commit();
    }

    private static void EnsureSchema(SqliteCommand command)
    {
        command.CommandText = "SELECT 1 FROM pragma_table_info('login_entries') WHERE name = 'value'";
        if (command.ExecuteScalar() is not null) return;

        // Login entries are disposable. Replace the legacy cache tables while holding the write lock.
        command.CommandText = """
            DROP TABLE IF EXISTS login_entries;
            DROP TABLE IF EXISTS cache_state;
            CREATE TABLE login_entries (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL);
            INSERT INTO login_entries (key, value) VALUES ('generation', '0');
            """;
        command.ExecuteNonQuery();
    }

    private static void DeleteEntries<T>(SqliteCommand command, string sql, SqliteType type, IEnumerable<T> ids) where T : notnull
    {
        command.Parameters.Clear();
        command.CommandText = sql;
        var parameter = command.Parameters.Add("$id", type);
        foreach (var id in ids)
        {
            parameter.Value = id;
            command.ExecuteNonQuery();
        }
    }

    private async Task<FileStream> AcquireGateAsync(CancellationToken cancellationToken)
    {
        LocalCacheFile.CreateDirectory(_directory);
        var start = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryAcquireGate() is { } gate) return gate;
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
        while (start.Elapsed < TimeSpan.FromSeconds(3));
        throw new IOException("Could not acquire the account login cache write lock.");
    }

    private FileStream? TryAcquireGate()
    {
        try { return new FileStream(Path.Combine(_directory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}
