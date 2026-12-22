using MailServer.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MailServer.Infrastructure;

// Local, disposable trigram index. Only complete normalized records may rule out a match.
internal sealed class LocalTextIndex
{
    private readonly SqliteConnectionStringBuilder _connection;
    private readonly int _mib;
    private readonly object _gate = new();
    private volatile bool _ready;
    private long _retry;
    private readonly SemaphoreSlim _searches = new(2);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal LocalTextIndex(IConfiguration config, string directory)
    {
        _connection = LocalCacheFile.Connection(directory, "search.db");
        _connection.Mode = SqliteOpenMode.ReadWriteCreate;
        _mib = Math.Clamp(config.GetValue("MailCache:SearchMiB", 128), 0, 1024);
    }

    private SqliteConnection Open()
    {
        if (!_ready) lock (_gate)
        {
            if (!_ready)
            {
                LocalCacheFile.CreateDirectory(Path.GetDirectoryName(_connection.DataSource)!);
                using var setup = LocalCacheFile.Open(_connection.ConnectionString);
                using var init = setup.CreateCommand();
                init.CommandText = """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS documents(
                        seq INTEGER PRIMARY KEY AUTOINCREMENT, id INTEGER UNIQUE, content TEXT, version INTEGER, expires INTEGER);
                    CREATE VIRTUAL TABLE IF NOT EXISTS bodies USING fts5(body, tokenize='trigram case_sensitive 1');
                    """;
                init.ExecuteNonQuery();
                _ready = true;
            }
        }
        return LocalCacheFile.Open(_connection.ConnectionString);
    }

    private void Pause()
    {
        _ready = false;
        Interlocked.Exchange(ref _retry, Now + 60);
    }

    private long _before = long.MaxValue;
    private long _nextScan;

    // Reuse existing normalized records on upgrade. Page newest-first and do not
    // churn cold history into a full cache. Never reparse the original MIME here.
    internal async Task<bool> WarmAsync(MailDbContext source, CancellationToken token)
    {
        if (_mib == 0 || Now < _nextScan || Now < Interlocked.Read(ref _retry)) return false;
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT (page_count - freelist_count) * page_size FROM pragma_page_count, pragma_freelist_count, pragma_page_size";
            if (Convert.ToInt64(cmd.ExecuteScalar()) > _mib * 750000L)
            {
                _nextScan = Now + 3600;
                return false;
            }
            var page = await source.MessageSearchRecords.AsNoTracking()
                .Where(x => x.Complete && x.Status == "Ready" && x.ParserVersion == MessageSearchBackfillService.ParserVersion && x.MessageId < _before)
                .OrderByDescending(x => x.MessageId).Take(8)
                .Select(x => new { x.MessageId, x.Message.ContentKey }).ToListAsync(token);
            if (page.Count == 0)
            {
                _before = long.MaxValue;
                _nextScan = Now + 3600;
                return false;
            }
            _before = page[^1].MessageId;
            var missing = page.ToDictionary(x => x.MessageId, x => x.ContentKey);
            cmd.CommandText = $"SELECT id,content FROM documents WHERE id IN ({string.Join(",",missing.Keys)}) AND expires>$now AND version=$version";
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.Parameters.AddWithValue("$version", MessageSearchBackfillService.ParserVersion);
            using (var rows = cmd.ExecuteReader())
                while (rows.Read())
                    if (missing.GetValueOrDefault(rows.GetInt64(0)) == rows.GetString(1)) missing.Remove(rows.GetInt64(0));
            if (missing.Count != 0)
            {
                var records = source.MessageSearchRecords.AsNoTracking().WhereIdIn(x => x.MessageId, missing.Keys)
                    .Select(x => new MessageSearchRecord { MessageId = x.MessageId, ParserVersion = x.ParserVersion,
                        Complete = x.Complete, Status = x.Status, Body = x.Body }).AsAsyncEnumerable();
                await foreach (var record in records.WithCancellation(token)) Add(record, missing[record.MessageId]);
            }
            return true;
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { Pause(); return false; }
    }

    internal void Add(MessageSearchRecord record, string key)
    {
        if (_mib == 0 || Now < Interlocked.Read(ref _retry) || !record.Complete || record.Status != "Ready" ||
            record.ParserVersion != MessageSearchBackfillService.ParserVersion || record.Body.Contains('\0')) return;
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA page_size";
            var pageSize = Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText = $"PRAGMA cache_size=-512; PRAGMA max_page_count={(_mib << 20) / pageSize};";
            cmd.ExecuteNonQuery();
            using var tx = db.BeginTransaction();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$id", record.MessageId);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$version", record.ParserVersion);
            cmd.Parameters.AddWithValue("$expiry", Now + 604800);
            cmd.Parameters.AddWithValue("$body", record.Body);
            cmd.CommandText = """
                DELETE FROM bodies WHERE rowid=(SELECT seq FROM documents WHERE id=$id);
                INSERT OR REPLACE INTO documents(id,content,version,expires) VALUES($id,$key,$version,$expiry);
                INSERT INTO bodies(rowid,body) VALUES(last_insert_rowid(),$body);
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { Pause(); }
    }

    internal void Trim()
    {
        if (_mib == 0 || !File.Exists(_connection.DataSource)) return;
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT (page_count - freelist_count) * page_size FROM pragma_page_count, pragma_freelist_count, pragma_page_size";
            var pressure = Convert.ToInt64(cmd.ExecuteScalar()) > _mib * 900000L;
            cmd.CommandText = """
                DELETE FROM bodies WHERE rowid IN (SELECT seq FROM documents WHERE expires <= $now OR $pressure ORDER BY seq LIMIT 512);
                DELETE FROM documents WHERE seq IN (SELECT seq FROM documents WHERE expires <= $now OR $pressure ORDER BY seq LIMIT 512);
                """;
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.Parameters.AddWithValue("$pressure", pressure);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { Pause(); }
    }

    internal Selection? Find(string needle)
    {
        if (_mib == 0 || Now < Interlocked.Read(ref _retry) || needle.Length is < 3 or > 512 ||
            needle.Contains('\0') || needle.EnumerateRunes().Take(3).Count() < 3 || !_searches.Wait(0)) return null;
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            // Sequence numbers are never reused. Rows added after this snapshot must fall back.
            cmd.CommandText = "SELECT coalesce(max(seq),0) FROM documents";
            var last = Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText = "SELECT rowid FROM bodies WHERE bodies MATCH $phrase LIMIT 8193";
            cmd.Parameters.AddWithValue("$phrase", "\"" + needle.Replace("\"", "\"\"") + "\"");
            using var reader = cmd.ExecuteReader();
            var hits = new HashSet<long>();
            while (reader.Read()) hits.Add(reader.GetInt64(0));
            if (hits.Count <= 8192) return new Selection(this, last, hits);
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { Pause(); }
        _searches.Release();
        return null;
    }

    internal sealed class Selection(LocalTextIndex index, long last, HashSet<long> hits) : IDisposable
    {
        public Dictionary<long,bool> Resolve(IEnumerable<MailboxItem> items)
        {
            var results = new Dictionary<long,bool>();
            var keys = items.DistinctBy(x => x.MessageId).ToDictionary(x => x.MessageId, x => x.ContentKey);
            if (keys.Count == 0 || last == 0) return results;
            try
            {
                using var db = index.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"SELECT id,seq,content FROM documents WHERE id IN ({string.Join(",", keys.Keys)}) AND seq <= $last AND version=$version AND expires>$now";
                cmd.Parameters.AddWithValue("$last", last);
                cmd.Parameters.AddWithValue("$now", Now);
                cmd.Parameters.AddWithValue("$version", MessageSearchBackfillService.ParserVersion);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetInt64(0);
                    if (keys[id] == reader.GetString(2)) results[id] = hits.Contains(reader.GetInt64(1));
                }
            }
            catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { index.Pause(); }
            return results;
        }
        public void Dispose() => index._searches.Release();
    }
}
