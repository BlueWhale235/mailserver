using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using MimeKit;

namespace MailServer.Infrastructure;

// Disposable local derivatives only. Neither authorization nor message state comes from this store.
public sealed class MailDiskCache
{
    internal LocalTextIndex TextIndex { get; }
    private readonly string _connection;
    private readonly string _directory;
    private readonly int _slots;
    private readonly int _files;
    private readonly SemaphoreSlim _io = new(2);
    private readonly object _schema = new();
    private volatile bool _ready;
    private long _hits, _misses, _errors;
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long Errors => Interlocked.Read(ref _errors);

    public MailDiskCache(IConfiguration configuration) : this(configuration, LocalCacheFile.DirectoryName) { }
    internal MailDiskCache(IConfiguration configuration, string root)
    {
        TextIndex = new(configuration, root);
        _directory = Path.GetFullPath(Path.Combine(root, "mime-v1"));
        var connection = LocalCacheFile.Connection(root);
        connection.Mode = SqliteOpenMode.ReadWriteCreate;
        _connection = connection.ConnectionString;
        _slots = Math.Clamp(configuration.GetValue("MailCache:MetadataSlots", 32768), 0, 262144);
        _files = Math.Clamp(configuration.GetValue("MailCache:FileSlots", 1024), 0, 16384);
    }

    private SqliteConnection Open()
    {
        if (!_ready) lock (_schema)
        {
            if (!_ready)
            {
                LocalCacheFile.CreateDirectory(Path.GetDirectoryName(_directory)!);
                using var db = LocalCacheFile.Open(_connection);
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS mail_derivatives(
                        slot INTEGER PRIMARY KEY, tag TEXT NOT NULL, expires INTEGER NOT NULL, payload BLOB NOT NULL);
                    """;
                cmd.ExecuteNonQuery();
                _ready = true;
            }
        }
        return LocalCacheFile.Open(_connection);
    }

    private static string Tag(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static int Slot(string tag, int count) => (int)(Convert.ToUInt32(tag[..8], 16) % count);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal static string HeaderKey(string content, string sender) => $"header1:{content}:{sender}";
    internal sealed record Headers(string Subject, string From, string To, string Cc)
    {
        internal static Headers Read(HeaderList h, string sender) =>
            new(h[HeaderId.Subject] ?? "", h[HeaderId.From] ?? sender, h[HeaderId.To] ?? "", h[HeaderId.Cc] ?? "");
    }

    internal Dictionary<string,T> Read<T>(IEnumerable<string> keys) where T : class
    {
        var result = new Dictionary<string,T>();
        if (_slots == 0 || !_io.Wait(0)) return result;
        try
        {
            var tags = keys.Distinct().ToDictionary(Tag);
            if (tags.Count == 0) return result;
            using var db = Open();
            foreach (var batch in tags.Keys.Chunk(128))
            {
                using var cmd = db.CreateCommand();
                var slots = string.Join(",", batch.Select(t => Slot(t, _slots)));
                cmd.CommandText = $"SELECT tag,payload FROM mail_derivatives WHERE slot IN ({slots}) AND expires > $now AND length(payload)<=8192";
                cmd.Parameters.AddWithValue("$now", Now);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!tags.TryGetValue(reader.GetString(0), out var key) || reader[1] is not byte[] bytes ||
                        bytes.Length < 32 || !SHA256.HashData(bytes.AsSpan(32)).AsSpan().SequenceEqual(bytes.AsSpan(0, 32)))
                        continue;
                    if (JsonSerializer.Deserialize<T>(bytes.AsSpan(32)) is { } value) result[key] = value;
                }
            }
            Interlocked.Add(ref _hits, result.Count);
            Interlocked.Add(ref _misses, tags.Count - result.Count);
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e) || e is JsonException)
        { Interlocked.Increment(ref _errors); _ready = false; }
        finally { _io.Release(); }
        return result;
    }

    // A full queue drops only derived data. Do not carry SMTP request state into a worker.
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Key, Headers Value)> _pending = new();
    private int _draining, _pendingCount;

    internal void QueueHeaders(string content, string sender, HeaderList headers)
    {
        if (_slots == 0 || Volatile.Read(ref _pendingCount) >= 64) return;
        try
        {
            QueueHeaders(content, sender, Headers.Read(headers, sender));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        { Interlocked.Increment(ref _errors); }
    }

    internal void QueueHeaders(string content, string sender, Headers value)
    {
        if (_slots == 0 || value.Subject.Length + value.From.Length + value.To.Length + value.Cc.Length > 8192) return;
        if (Interlocked.Increment(ref _pendingCount) > 64)
        {
            Interlocked.Decrement(ref _pendingCount);
            return;
        }
        _pending.Enqueue((HeaderKey(content, sender), value));
        if (Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static cache => cache.Drain(), this, false);
    }

    private void Drain()
    {
        do
        {
            while (_pending.TryDequeue(out var item))
            {
                Interlocked.Decrement(ref _pendingCount);
                Put(item.Key, item.Value);
            }
            Volatile.Write(ref _draining, 0);
        } while (!_pending.IsEmpty && Interlocked.CompareExchange(ref _draining, 1, 0) == 0);
    }

    internal void Put<T>(string key, T value)
    {
        if (_slots == 0 || !_io.Wait(0)) return;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            if (bytes.Length > 8192 - 32) return;
            var tag = Tag(key);
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO mail_derivatives VALUES($slot,$tag,$expires,$data)";
            cmd.Parameters.AddWithValue("$slot", Slot(tag, _slots));
            cmd.Parameters.AddWithValue("$tag", tag);
            cmd.Parameters.AddWithValue("$expires", Now + 7 * 86400);
            cmd.Parameters.AddWithValue("$data", (byte[])[.. SHA256.HashData(bytes), .. bytes]);
            cmd.ExecuteNonQuery();
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e) || e is JsonException or InvalidOperationException)
        { Interlocked.Increment(ref _errors); _ready = false; }
        finally { _io.Release(); }
    }

    internal const int FileLimit = 256 * 1024;
    private string FilePath(string tag) => Path.Combine(_directory, Slot(tag, _files) + ".bin");

    internal async Task<byte[]?> ReadFileAsync(string key, CancellationToken token)
    {
        if (_files == 0 || !_io.Wait(0)) return null;
        var hit = false;
        try
        {
            var tag = Tag(key);
            var path = FilePath(tag);
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddHours(-12))
                return null;
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, true);
            if (input.Length is < 64 or > FileLimit + 64) return null;
            var header = new byte[64];
            await input.ReadExactlyAsync(header, token);
            if (!header.AsSpan(0,32).SequenceEqual(Convert.FromHexString(tag))) return null;
            var bytes = new byte[input.Length - 64];
            await input.ReadExactlyAsync(bytes, token);
            if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(header.AsSpan(32))) return null;
            hit = true;
            Interlocked.Increment(ref _hits);
            return bytes;
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { Interlocked.Increment(ref _errors); return null; }
        finally
        {
            if (!hit) Interlocked.Increment(ref _misses);
            _io.Release();
        }
    }

    internal async Task SaveFileAsync(string key, byte[] bytes, CancellationToken token)
    {
        if (_files == 0 || bytes.Length > FileLimit || !_io.Wait(0)) return;
        var tmp = Path.Combine(_directory, Guid.NewGuid() + ".tmp");
        try
        {
            LocalCacheFile.CreateDirectory(Path.GetDirectoryName(_directory)!);
            LocalCacheFile.CreateDirectory(_directory);
            var tag = Tag(key);
            await using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await file.WriteAsync(Convert.FromHexString(tag), token);
                await file.WriteAsync(SHA256.HashData(bytes), token);
                await file.WriteAsync(bytes, token);
            }
            File.Move(tmp, FilePath(tag), true);
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { Interlocked.Increment(ref _errors); }
        finally
        {
            _io.Release();
            try { File.Delete(tmp); } catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { }
        }
    }

    internal void Trim()
    {
        TextIndex.Trim();
        try
        {
            if (_slots > 0)
            {
                using var db = Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "DELETE FROM mail_derivatives WHERE expires <= $now OR slot >= $slots";
                cmd.Parameters.AddWithValue("$now", Now);
                cmd.Parameters.AddWithValue("$slots", _slots);
                cmd.ExecuteNonQuery();
            }
            if (Directory.Exists(_directory))
                foreach (var file in new DirectoryInfo(_directory).EnumerateFiles())
                    if (file.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-12) &&
                        file.Extension is ".bin" or ".tmp") file.Delete();
        }
        catch (Exception e) when (LocalCacheFile.IsUnavailable(e)) { Interlocked.Increment(ref _errors); }
    }
}
