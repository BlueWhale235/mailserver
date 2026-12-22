using System.Net;
using System.Text.Json;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MailServer.Infrastructure;

public sealed record LoginProtection(int WindowMinutes = 15, int MaximumFailures = 5, int BlockMinutes = 30)
{
    public void Validate()
    {
        if (WindowMinutes is < 1 or > 1440 || MaximumFailures is < 1 or > 1000 || BlockMinutes is < 0 or > 10080)
            throw new ArgumentException("登录防护参数超出允许范围。");
    }
}

public sealed record ConnectionQuota(int PerMinute, int Burst, int MaximumConcurrent)
{
    public void Validate()
    {
        if (PerMinute is < 1 or > 100000 || Burst is < 1 or > 100000 || MaximumConcurrent is < 1 or > 10000)
            throw new ArgumentException("连接限制参数超出允许范围。");
    }
}

public sealed record ConnectionProtectionSettings(
    LoginProtection SmtpLogin,
    LoginProtection ImapLogin,
    ConnectionQuota SmtpInbound,
    ConnectionQuota SmtpSubmission,
    ConnectionQuota Imap,
    int MaximumTrackedSources,
    int TlsHandshakeSeconds,
    int PreAuthenticationSeconds)
{
    public bool Enabled { get; init; } = true;

    public static ConnectionProtectionSettings Default { get; } = new(
        new(), new(), new(120, 30, 16), new(60, 20, 10), new(60, 20, 20), 4096, 10, 120);

    public void Validate()
    {
        if (SmtpLogin is null || ImapLogin is null || SmtpInbound is null || SmtpSubmission is null || Imap is null)
            throw new ArgumentException("连接防护设置不完整。");
        SmtpLogin.Validate(); ImapLogin.Validate();
        SmtpInbound.Validate(); SmtpSubmission.Validate(); Imap.Validate();
        if (MaximumTrackedSources is < 128 or > 65536 || TlsHandshakeSeconds is < 1 or > 120
            || PreAuthenticationSeconds is < 1 or > 3600)
            throw new ArgumentException("记录容量或连接超时超出允许范围。");
    }
    // Preserve the previous opt-out from login blocking while enforcing connection quotas.
    internal ConnectionProtectionSettings AlwaysEnabled() => Enabled ? this : this with
    {
        Enabled = true,
        SmtpLogin = SmtpLogin with { BlockMinutes = 0 },
        ImapLogin = ImapLogin with { BlockMinutes = 0 },
    };
}

public enum ProtectedConnectionGroup { SmtpInbound, SmtpSubmission, Imap }
public enum ProtectedLoginProtocol { Smtp, Imap }

// One lock covers capacity, admission and release: no concurrent caller can bypass an IP quota.
public sealed class ConnectionProtection(IConfiguration configuration, ILogger<ConnectionProtection>? logger = null)
{
    private sealed class SourceState
    {
        public DateTimeOffset LastSeen;
        public string Key = string.Empty;
        public LinkedListNode<SourceState>? IdleNode;
        public readonly QuotaState[] Quotas = [new(), new(), new()];
        public readonly LoginState[] Logins = [new(), new()];
        public bool Active => Quotas.Any(x => x.Active > 0);
        public bool Protected(DateTimeOffset now) => Logins.Any(x => x.BlockedUntil > now || x.WindowUntil > now);
    }
    private sealed class QuotaState { public double Tokens = -1; public DateTimeOffset RefilledAt; public int Active; }
    private sealed class LoginState { public int Failures; public DateTimeOffset WindowUntil; public DateTimeOffset BlockedUntil; }
    private readonly object _sync = new();
    private readonly Dictionary<string, SourceState> _sources = new(StringComparer.Ordinal);
    private readonly LinkedList<SourceState> _idle = new();
    private ConnectionProtectionSettings _settings = Initial(configuration);
    private DateTimeOffset _nextCleanup;
    private DateTimeOffset _nextPressureCleanup;
    private DateTimeOffset _nextRejectionReport;
    private long _rejectionsSinceReport;
    public ConnectionProtectionSettings Settings { get { lock (_sync) return _settings; } }
    public int TrackedSources { get { lock (_sync) return _sources.Count; } }

    public static string Normalize(IPAddress address) =>
        (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

    public bool IsAuthBlocked(ProtectedLoginProtocol protocol, IPAddress address, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!_sources.TryGetValue(Normalize(address), out var state)) return false;
            var blocked = state.Logins[(int)protocol].BlockedUntil > now;
            if (blocked) NoteRejection(now);
            return blocked;
        }
    }

    public bool RecordAuthFailure(ProtectedLoginProtocol protocol, IPAddress address, DateTimeOffset now)
    {
        lock (_sync)
        {
            var policy = protocol == ProtectedLoginProtocol.Smtp ? _settings.SmtpLogin : _settings.ImapLogin;
            if (policy.BlockMinutes == 0) return false;
            var state = GetOrCreate(Normalize(address), now);
            if (state is null) { NoteRejection(now); return true; } // At capacity, fail closed.
            var login = state.Logins[(int)protocol];
            if (login.BlockedUntil > now) return true;
            if (login.WindowUntil <= now)
            {
                login.Failures = 0;
                login.WindowUntil = now.AddMinutes(policy.WindowMinutes);
            }
            login.Failures++;
            state.LastSeen = now;
            if (login.Failures >= policy.MaximumFailures) login.BlockedUntil = now.AddMinutes(policy.BlockMinutes);
            UpdateIdle(state, now);
            return login.Failures >= policy.MaximumFailures;
        }
    }

    public bool TryAcquire(ProtectedConnectionGroup group, IPAddress address, DateTimeOffset now, out IDisposable? permit)
    {
        permit = null;
        lock (_sync)
        {
            var state = GetOrCreate(Normalize(address), now);
            if (state is null) { NoteRejection(now); return false; }
            var policy = group switch
            {
                ProtectedConnectionGroup.SmtpInbound => _settings.SmtpInbound,
                ProtectedConnectionGroup.SmtpSubmission => _settings.SmtpSubmission,
                _ => _settings.Imap
            };
            var quota = state.Quotas[(int)group];
            if (quota.Tokens < 0) quota.Tokens = policy.Burst;
            else quota.Tokens = Math.Min(policy.Burst, quota.Tokens +
                Math.Max(0, (now - quota.RefilledAt).TotalMinutes) * policy.PerMinute);
            quota.RefilledAt = now;
            state.LastSeen = now;
            if (quota.Tokens < 1 || quota.Active >= policy.MaximumConcurrent)
            {
                NoteRejection(now);
                return false;
            }
            quota.Tokens -= 1;
            quota.Active++;
            UpdateIdle(state, now);
            permit = new Permit(this, state, group);
            return true;
        }
    }

    public void Apply(ConnectionProtectionSettings settings)
    {
        settings.Validate();
        settings = settings.AlwaysEnabled();
        lock (_sync)
        {
            var disableSmtp = _settings.SmtpLogin.BlockMinutes > 0 && settings.SmtpLogin.BlockMinutes == 0;
            var disableImap = _settings.ImapLogin.BlockMinutes > 0 && settings.ImapLogin.BlockMinutes == 0;
            if (disableSmtp || disableImap)
            {
                foreach (var source in _sources.Values)
                {
                    if (disableSmtp) source.Logins[(int)ProtectedLoginProtocol.Smtp] = new();
                    if (disableImap) source.Logins[(int)ProtectedLoginProtocol.Imap] = new();
                }
            }
            _settings = settings;
            Cleanup(DateTimeOffset.UtcNow, force: true, forAdmission: false);
        }
    }

    private SourceState? GetOrCreate(string key, DateTimeOffset now)
    {
        if (_sources.TryGetValue(key, out var existing))
        {
            existing.LastSeen = now;
            UpdateIdle(existing, now);
            return existing;
        }
        if (_sources.Count >= _settings.MaximumTrackedSources && _idle.First is { } oldest)
        {
            _idle.RemoveFirst();
            oldest.Value.IdleNode = null;
            _sources.Remove(oldest.Value.Key);
        }
        if (_sources.Count >= _settings.MaximumTrackedSources)
        {
            // Source churn must not turn every rejected connection into a full dictionary scan.
            if (now < _nextPressureCleanup) return null;
            _nextPressureCleanup = now.AddSeconds(1);
            Cleanup(now, force: true, forAdmission: true);
        }
        else Cleanup(now, force: false, forAdmission: true);
        if (_sources.Count >= _settings.MaximumTrackedSources) return null;
        var created = new SourceState { LastSeen = now, Key = key };
        _sources.Add(key, created);
        UpdateIdle(created, now);
        return created;
    }

    private void Cleanup(DateTimeOffset now, bool force, bool forAdmission)
    {
        if (!force && now < _nextCleanup) return;
        _nextCleanup = now.AddSeconds(30);
        // Periodically promote sources whose authentication protection has expired.
        // Admission evicts directly from this list instead of sorting the source table.
        foreach (var source in _sources.Values)
            if (source.IdleNode is null && !source.Active && !source.Protected(now)) UpdateIdle(source, now);
        while (_idle.First is { } node)
        {
            var excess = _sources.Count - _settings.MaximumTrackedSources + (forAdmission ? 1 : 0);
            if (excess <= 0 && now - node.Value.LastSeen <= TimeSpan.FromMinutes(2)) break;
            _idle.RemoveFirst();
            node.Value.IdleNode = null;
            _sources.Remove(node.Value.Key);
        }
    }

    private void UpdateIdle(SourceState state, DateTimeOffset now)
    {
        if (state.IdleNode is not null) { _idle.Remove(state.IdleNode); state.IdleNode = null; }
        if (!state.Active && !state.Protected(now)) state.IdleNode = _idle.AddLast(state);
    }

    // The log volume is independent of the number of refused connections.
    private void NoteRejection(DateTimeOffset now)
    {
        _rejectionsSinceReport++;
        if (now < _nextRejectionReport) return;
        logger?.LogWarning("Connection protection rejected {Count} attempts since the previous report.",
            _rejectionsSinceReport);
        _rejectionsSinceReport = 0;
        _nextRejectionReport = now.AddSeconds(30);
    }

    private sealed class Permit(ConnectionProtection owner, SourceState state, ProtectedConnectionGroup group) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._sync)
            {
                state.Quotas[(int)group].Active--;
                if (owner._sources.TryGetValue(state.Key, out var current) && ReferenceEquals(current, state))
                    owner.UpdateIdle(state, state.LastSeen);
            }
        }
    }

    internal static ConnectionProtectionSettings Initial(IConfiguration configuration)
    {
        var legacy = new LoginProtection(
            configuration.GetValue("SmtpAbuse:AuthenticationWindowMinutes", 15),
            configuration.GetValue("SmtpAbuse:MaximumAuthenticationFailures", 5),
            configuration.GetValue("SmtpAbuse:AuthenticationBlockMinutes", 30));
        return ConnectionProtectionSettings.Default with { SmtpLogin = legacy };
    }
}

public sealed class ConnectionProtectionSettingsService(IDbContextFactory<MailDbContext> factory,
    ConfigurationSnapshotCache cache, IConfiguration configuration,
    ResourceRuntime? runtime = null, ConnectionProtection? protection = null)
{
    public const string Key = "security:connection-protection";
    public async Task<ConnectionProtectionSettings> ReadAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var json = await db.SystemSettings.AsNoTracking().Where(x => x.Key == Key)
            .Select(x => x.Value).SingleOrDefaultAsync(token);
        if (json is null) return ConnectionProtection.Initial(configuration);
        var result = JsonSerializer.Deserialize<ConnectionProtectionSettings>(json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new FormatException("连接防护设置无效。");
        result.Validate();
        return result.AlwaysEnabled();
    }

    public async Task<ConnectionProtectionSettings> SaveAsync(ConnectionProtectionSettings settings, string actor, CancellationToken token)
    {
        settings.Validate();
        settings = settings.AlwaysEnabled();
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(token) : null;
        var version = await ConfigurationVersionService.BumpAsync(db, ConfigurationScopes.Settings, token);
        var row = await db.SystemSettings.SingleOrDefaultAsync(x => x.Key == Key, token);
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (row is null) db.SystemSettings.Add(new SystemSetting { Key = Key, Value = json });
        else row.Value = json;
        db.AuditRecords.Add(new AuditRecord { Actor = actor, Action = "security.connection-protection.update",
            Resource = "security:connection-protection", Detail = "updated" });
        await db.SaveChangesAsync(token);
        if (transaction is not null) await transaction.CommitAsync(token);
        cache.ObserveCommittedVersion(ConfigurationScopes.Settings, version);
        return settings;
    }

    public async Task<ConnectionProtectionStatus> StatusAsync(CancellationToken token)
    {
        var desired = await ReadAsync(token);
        if (runtime is null || protection is null || runtime.Role is not ("smtp" or "imap" or "all"))
            return new ConnectionProtectionStatus([]);
        var state = runtime.Snapshot().ApplyFailed ? "error"
            : protection.Settings == desired ? "applied" : "applying";
        var roles = runtime.Role == "all" ? "smtp,imap" : runtime.Role;
        return new ConnectionProtectionStatus([
            new ConnectionProtectionProcessStatus(Environment.MachineName, roles, DateTimeOffset.UtcNow,
                state, protection.TrackedSources)
        ]);
    }
}

public sealed record ConnectionProtectionProcessStatus(string InstanceName, string Roles,
    DateTimeOffset LastSeenAt, string State, int TrackedSources);
public sealed record ConnectionProtectionStatus(IReadOnlyList<ConnectionProtectionProcessStatus> Processes);
