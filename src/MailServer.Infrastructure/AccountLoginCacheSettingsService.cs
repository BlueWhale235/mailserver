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
    AccountLoginCache? cache = null) : IHostedService
{
    private const string Key = "cache:account-login";
    private bool Supported => cache is not null && runtime.Role == "all";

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

        using var gate = Supported && cache!.Initialized ? await cache.LockAsync(cancellationToken) : null;
        // While the gate is held, login can use the business DB but cannot refill credentials.
        if (gate is not null) cache!.ClearEntries();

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
        if (Supported) cache!.Apply(settings);
        configurationCache.ObserveCommittedVersion(ConfigurationScopes.Settings, version);
        return new(settings.TtlSeconds, Supported);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!Supported) return;
        try
        {
            var settings = await ReadAsync(cancellationToken);
            cache!.Apply(new(settings.TtlSeconds));
            await cache.StartAsync(cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Could not load account login cache settings. Login will use the mail database.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => cache?.StopAsync(cancellationToken) ?? Task.CompletedTask;
}
