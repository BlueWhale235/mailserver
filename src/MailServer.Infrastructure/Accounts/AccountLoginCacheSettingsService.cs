using System.Text.Json;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailServer.Infrastructure;

public sealed record AccountLoginCacheSettings(int TtlSeconds)
{
    public const int MaximumTtlSeconds = 365 * 24 * 60 * 60;

    internal static AccountLoginCacheSettings FromConfiguration(IConfiguration configuration) => new(
        Math.Clamp(configuration.GetValue("AccountLoginCache:TtlSeconds", 30), 1, MaximumTtlSeconds));
}

public sealed record AccountLoginCacheSettingsView(int TtlSeconds, bool Supported);

public sealed class AccountLoginCacheSettingsService(
    IDbContextFactory<MailDbContext> dbFactory,
    IConfiguration configuration,
    ResourceRuntime runtime,
    ConfigurationSnapshotCache configurationCache,
    ILogger<AccountLoginCacheSettingsService> logger,
    AccountLoginCache? cache = null) : BackgroundService
{
    private const string Key = "cache:account-login";
    private bool Supported => cache is not null && runtime.Role == "all" && !configuration.GetValue("Node:Enabled", false);

    public async Task<AccountLoginCacheSettingsView> ReadAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var json = await db.SystemSettings.AsNoTracking()
            .Where(setting => setting.Key == Key)
            .Select(setting => setting.Value)
            .SingleOrDefaultAsync(cancellationToken);
        var settings = json is null
            ? AccountLoginCacheSettings.FromConfiguration(configuration)
            : JsonSerializer.Deserialize<AccountLoginCacheSettings>(json)
                ?? throw new FormatException("Invalid account login cache settings.");
        return new(settings.TtlSeconds, Supported);
    }

    public async Task<AccountLoginCacheSettingsView> SaveAsync(AccountLoginCacheSettings settings,
        string actor, CancellationToken cancellationToken)
    {
        if (settings.TtlSeconds is < 1 or > AccountLoginCacheSettings.MaximumTtlSeconds)
            throw new ArgumentOutOfRangeException(nameof(settings.TtlSeconds), "缓存时间须为 1 至 31536000 秒。");

        using var gate = cache is null ? null : await cache.LockAsync(cancellationToken);
        // While the gate is held, login can use the business DB but cannot refill credentials.
        cache?.ResetPolicyIfPresent(0);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var version = await ConfigurationVersionService.BumpAsync(db, ConfigurationScopes.Settings, cancellationToken);
        var saved = await db.SystemSettings.SingleOrDefaultAsync(setting => setting.Key == Key, cancellationToken);
        var json = JsonSerializer.Serialize(settings);
        if (saved is null) db.SystemSettings.Add(new SystemSetting { Key = Key, Value = json });
        else saved.Value = json;
        db.AuditRecords.Add(new AuditRecord
        {
            Actor = actor, Action = "settings.account-login-cache.update", Resource = "settings:cache",
            Detail = json
        });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        cache?.ResetPolicyIfPresent(settings.TtlSeconds);
        configurationCache.ObserveCommittedVersion(ConfigurationScopes.Settings, version);
        return new(settings.TtlSeconds, Supported);
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (!Supported) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(token)) cache!.Prune();
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!Supported) return;
        try
        {
            using var gate = await cache!.LockAsync(cancellationToken);
            var settings = await ReadAsync(cancellationToken);
            cache.Start(settings.TtlSeconds);
            await base.StartAsync(cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Could not load account login cache settings. Login will use the mail database.");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (cache is not null) await cache.StopAsync(cancellationToken);
    }
}
