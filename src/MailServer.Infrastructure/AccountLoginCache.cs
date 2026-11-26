using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MailServer.Infrastructure;

internal sealed record AccountLoginRecord(Guid AccountId, Guid DomainId, string PasswordHash);

/// <summary>
/// A disposable SQLite credential cache for a single host. Administrative CLI
/// commands on that host use the same file to invalidate entries.
/// </summary>
public sealed class AccountLoginCache
{
    private const int MaximumEntries = 4096;
    private readonly string _directory;
    private readonly string _databasePath;
    private readonly SqliteConnectionStringBuilder _connection;
    private readonly ILogger<AccountLoginCache> _logger;
    private readonly bool _combinedHost;
    private volatile AccountLoginCacheSettings _settings;
    private volatile bool _ready;

    public AccountLoginCache(IConfiguration configuration, ILogger<AccountLoginCache> logger)
    {
        _logger = logger;
        _connection = LocalCacheFile.Connection(configuration);
        _databasePath = _connection.DataSource;
        _directory = Path.GetDirectoryName(_databasePath)!;
        _combinedHost = configuration.GetValue("RunAll:Enabled", false);
        _settings = AccountLoginCacheSettings.FromConfiguration(configuration);
    }

    internal bool Initialized => _ready;
    internal void Apply(AccountLoginCacheSettings settings) => _settings = settings;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _ready = false;
        try
        {
            using var gate = await AcquireGateAsync(cancellationToken);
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
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS cache_state (
                    id INTEGER PRIMARY KEY, generation INTEGER NOT NULL
                );
                INSERT OR IGNORE INTO cache_state VALUES (1, 0);
                CREATE TABLE IF NOT EXISTS login_entries (
                    key TEXT PRIMARY KEY, account_id TEXT NOT NULL, domain_id TEXT NOT NULL,
                    password_hash TEXT NOT NULL, expires_at INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS login_entries_account ON login_entries(account_id);
                CREATE INDEX IF NOT EXISTS login_entries_domain ON login_entries(domain_id);
                CREATE INDEX IF NOT EXISTS login_entries_expiry ON login_entries(expires_at);
                UPDATE cache_state SET generation = generation + 1 WHERE id = 1;
                DELETE FROM login_entries;
                """;
            command.ExecuteNonQuery();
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
                SELECT generation, account_id, domain_id, password_hash
                FROM cache_state
                LEFT JOIN login_entries ON key = $key AND expires_at > $now
                WHERE id = 1
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return default;
            var generation = reader.GetInt64(0);
            if (!reader.IsDBNull(1))
                return (generation, new AccountLoginRecord(reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3)));

            // A miss during a pending mutation may read the old business record.
            // Grant a refill generation only when the caller can start its DB read
            // outside that mutation. Any later mutation advances the generation.
            using var gate = TryAcquireGate();
            return gate is null ? default : (generation, null);
        }
        catch (Exception error) when (LocalCacheFile.IsUnavailable(error))
        {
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
            command.CommandText = """
                INSERT INTO login_entries (key, account_id, domain_id, password_hash, expires_at)
                SELECT $key, $account, $domain, $hash, $expires
                FROM cache_state WHERE id = 1 AND generation = $generation
                ON CONFLICT(key) DO UPDATE SET account_id = excluded.account_id,
                    domain_id = excluded.domain_id, password_hash = excluded.password_hash,
                    expires_at = excluded.expires_at
                """;
            var now = DateTimeOffset.UtcNow;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$account", account.AccountId);
            command.Parameters.AddWithValue("$domain", account.DomainId);
            command.Parameters.AddWithValue("$hash", account.PasswordHash);
            command.Parameters.AddWithValue("$expires", now.AddSeconds(_settings.TtlSeconds).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$generation", generation);
            if (command.ExecuteNonQuery() == 0) return;
            command.Parameters.Clear();
            command.CommandText = """
                DELETE FROM login_entries WHERE expires_at <= $now;
                DELETE FROM login_entries WHERE rowid IN (
                    SELECT rowid FROM login_entries ORDER BY expires_at DESC, rowid DESC LIMIT -1 OFFSET $limit
                );
                """;
            command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$limit", MaximumEntries);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (Exception error) when (LocalCacheFile.IsUnavailable(error))
        {
            _logger.LogDebug(error, "Account login cache refill failed.");
        }
    }

    internal Task<FileStream> LockAsync(CancellationToken cancellationToken) =>
        AcquireGateAsync(cancellationToken);

    internal async Task<FileStream?> LockForInvalidationAsync(CancellationToken cancellationToken)
    {
        if (!_combinedHost && !File.Exists(_databasePath)) return null;
        return await LockAsync(cancellationToken).ConfigureAwait(false);
    }

    // Settings changes discard entries calculated with the preceding TTL.
    internal void ClearEntries()
    {
        using var db = LocalCacheFile.Open(_connection.ConnectionString);
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE cache_state SET generation = generation + 1 WHERE id = 1; DELETE FROM login_entries";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    // Call with the gate held. Commit the invalidation before changing the business
    // database, so a process crash after that commit cannot leave old credentials cached.
    internal void Invalidate(IReadOnlyList<Guid> accounts, IReadOnlyList<Guid> domains)
    {
        SqliteConnection db;
        try { db = LocalCacheFile.Open(_connection.ConnectionString); }
        catch (SqliteException error) when (error.SqliteErrorCode == 14 && Directory.Exists(_directory)
            && !File.Exists(_databasePath))
        {
            // The combined host has not created its cache yet.
            return;
        }
        using (db)
        using (var transaction = db.BeginTransaction())
        using (var command = db.CreateCommand())
        {
            command.Transaction = transaction;
            // Split mail hosts may have created the shared file before any combined host.
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'login_entries'";
            if (command.ExecuteScalar() is null) return;
            command.CommandText = "UPDATE cache_state SET generation = generation + 1 WHERE id = 1";
            command.ExecuteNonQuery();
            DeleteEntries(command, "DELETE FROM login_entries WHERE account_id = $id", accounts);
            DeleteEntries(command, "DELETE FROM login_entries WHERE domain_id = $id", domains);
            transaction.Commit();
        }
    }

    private static void DeleteEntries(SqliteCommand command, string sql, IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0) return;
        command.Parameters.Clear();
        command.CommandText = sql;
        var parameter = command.Parameters.Add("$id", SqliteType.Text);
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
