using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;

namespace MailServer.Infrastructure;

public sealed record CacheBudgetAllocation(long ConfigurationBytes, long FetchMetadataBytes, long DiagnosticsBytes)
{
    public long HeadersBytes { get; init; }
    public long PlanningBytes { get; init; }
    public long PeerBytes { get; init; }
    public long TotalBytes => ConfigurationBytes + FetchMetadataBytes + DiagnosticsBytes + HeadersBytes + PlanningBytes + PeerBytes;
}

/// <summary>Shares the process cache allowance between byte-budgeted consumers.</summary>
public sealed class ResourceCacheBudget
{
    internal BudgetCache Headers { get; } = new(0);
    internal BudgetCache Planning { get; } = new(0);
    internal BudgetCache Peers { get; } = new(0);
    public long AuxiliaryBytes => Headers.Bytes + Planning.Bytes + Peers.Bytes;
    private readonly string _role;
    private CacheBudgetAllocation _allocation = new(0, 0, 0);
    public CacheBudgetAllocation Allocation => Volatile.Read(ref _allocation);
    public event Action<CacheBudgetAllocation>? Changed;

    public ResourceCacheBudget(string role, IConfiguration configuration)
    {
        _role = role;
        var bytes = configuration.GetValue("ConfigurationCache:SizeLimitBytes", 4L * 1024 * 1024);
        if (role is "api" or "cli") bytes /= 4;
        Resize(bytes, configuration.GetValue("ConfigurationCache:Enabled", true));
    }

    public CacheBudgetAllocation Resize(long bytes, bool configurationEnabled)
    {
        bytes = Math.Max(0, bytes);
        var diagnostics = _role is "api" or "cli" ? bytes : bytes / 4;
        var fetch = _role is "imap" or "all" ? bytes / 4 : 0;
        var configuration = configurationEnabled && _role is "smtp" or "imap" or "worker" or "all"
            ? bytes - diagnostics - fetch : 0;
        // At very small budgets there is no room for even one useful auxiliary entry.
        var available = diagnostics >= 16384 ? diagnostics : 0;
        var headers = _role is "all" or "api" ? Math.Min(2L << 20, available / 3) : 0;
        var planning = _role is "all" or "smtp" ? Math.Min(512L << 10, available / 6) : 0;
        var peers = _role is "all" or "worker" ? Math.Min(256L << 10, available / 12) : 0;
        Headers.Resize(headers);
        Planning.Resize(planning);
        Peers.Resize(peers);
        var allocation = new CacheBudgetAllocation(configuration, fetch, diagnostics - headers - planning - peers)
            { HeadersBytes = headers, PlanningBytes = planning, PeerBytes = peers };
        if (Interlocked.Exchange(ref _allocation, allocation) != allocation) Changed?.Invoke(allocation);
        return allocation;
    }
}

// Cache entries may outlive the caller's read, but never retain open files or tracked entities.
internal sealed class BudgetCache(long capacity) : IDisposable
{
    private readonly object _gate = new();
    private long _limit = capacity;
    private MemoryCache _cache = Create(capacity);
    private static MemoryCache Create(long bytes) => new(new MemoryCacheOptions { SizeLimit = bytes, TrackStatistics = true });
    public MemoryCacheStatistics? GetCurrentStatistics() { lock (_gate) return _cache.GetCurrentStatistics(); }
    public long Bytes => GetCurrentStatistics()?.CurrentEstimatedSize ?? 0;
    public bool TryGetValue(object key, out object? value) { lock (_gate) return _cache.TryGetValue(key, out value); }
    public void Put(object key, object value, long bytes, int seconds)
    {
        lock (_gate)
        {
            if (bytes > _limit) return;
            using var entry = _cache.CreateEntry(key);
            entry.Size = bytes;
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(seconds);
            entry.Value = value;
        }
    }
    public void Resize(long bytes)
    {
        lock (_gate)
        {
            if (_limit == bytes) return;
            _cache.Dispose();
            _cache = Create(bytes);
            _limit = bytes;
        }
    }
    public void Dispose() { lock (_gate) _cache.Dispose(); }
}
