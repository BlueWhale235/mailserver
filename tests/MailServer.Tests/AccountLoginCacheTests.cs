using MailServer.Domain;
using MailServer.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace MailServer.Tests;

public sealed class AccountLoginCacheTests
{
    private const string Address = "alice@example.test";
    private const string Key = "account_login:" + Address;
    private const string OldPassword = "old mailbox password";
    private const string NewPassword = "new mailbox password";

    [Fact]
    public async Task SuccessfulLoginSkipsDatabaseUntilResetByAnotherServiceProvider()
    {
        await using var scenario = await Scenario.CreateAsync();
        var auth = scenario.Authenticator;
        Assert.Null(await auth.AuthenticateMailboxAsync(Address, "wrong password", default));
        Assert.Null(scenario.Cache.Read(Key).Account);
        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        var cachedOnly = new AccountAuthenticator(new UnavailableFactory(), scenario.Credentials, scenario.Cache);
        Assert.Equal(scenario.AccountId, await cachedOnly.AuthenticateMailboxAsync(" <ALICE@EXAMPLE.TEST.> ", OldPassword, default));
        Assert.Null(await cachedOnly.AuthenticateMailboxAsync(Address, "wrong password", default));
        var oldFill = scenario.Cache.Read(Key);

        var cli = scenario.Other.GetRequiredService<AdminApplicationService>();
        await cli.SetAccountPasswordAsync(scenario.AccountId, NewPassword, "test", default);

        scenario.Cache.Store(Key, oldFill.Generation!.Value, oldFill.Account!);
        Assert.Null(scenario.Cache.Read(Key).Account);
        Assert.Null(await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(Address, NewPassword, default));
        Assert.Equal(scenario.AccountId, await cachedOnly.AuthenticateMailboxAsync(Address, NewPassword, default));
    }

    [Fact]
    public async Task StartupClearsOldEntriesAndExplicitDomainTransactionBlocksRefill()
    {
        await using var scenario = await Scenario.CreateAsync();
        var auth = scenario.Authenticator;
        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        await scenario.Cache.StopAsync(default);
        await scenario.Settings.StartAsync(default);
        Assert.Null(scenario.Cache.Read(Key).Account);
        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        var before = scenario.Cache.Read(Key);

        await using var db = await scenario.Other.GetRequiredService<IDbContextFactory<MailDbContext>>().CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var domain = await db.Domains.SingleAsync();
        domain.IsActive = false;
        await db.SaveChangesAsync();
        var during = scenario.Cache.Read(Key);
        Assert.Null(during.Account);
        Assert.Null(during.Generation);
        await transaction.CommitAsync();

        scenario.Cache.Store(Key, before.Generation!.Value, before.Account!);
        Assert.Null(await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        domain.IsActive = true;
        await db.SaveChangesAsync();
        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(Address, OldPassword, default));

        domain.Name = "renamed.example.test";
        await db.SaveChangesAsync();
        Assert.Null(scenario.Cache.Read(Key).Account);
        Assert.Null(await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        const string renamedAddress = "alice@renamed.example.test";
        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(renamedAddress, OldPassword, default));
        await scenario.Other.GetRequiredService<AdminApplicationService>()
            .DisableDomainAccountsAsync(domain.Id, [scenario.AccountId], "test", default);
        Assert.Null(await auth.AuthenticateMailboxAsync(renamedAddress, OldPassword, default));
    }

    [Fact]
    public async Task ClearingTheCacheDiscardsInFlightRefillsAndPreservesAuthentication()
    {
        await using var scenario = await Scenario.CreateAsync();
        Assert.Equal(scenario.AccountId, await scenario.Authenticator.AuthenticateMailboxAsync(Address, OldPassword, default));
        var old = scenario.Cache.Read(Key);
        Assert.Equal(1L, scenario.Cache.EntryCount);
        await scenario.Cache.ClearAsync(default);
        scenario.Cache.Store(Key, old.Generation!.Value, old.Account!);
        Assert.Null(scenario.Cache.Read(Key).Account);
        Assert.Equal(0L, scenario.Cache.EntryCount);
        Assert.Equal(scenario.AccountId, await scenario.Authenticator.AuthenticateMailboxAsync(Address, OldPassword, default));
        Assert.True(scenario.Cache.Fills >= 2);
    }

    [Fact]
    public async Task SettingsApplyImmediatelyAndPersistWithThe365DayLimit()
    {
        await using var scenario = await Scenario.CreateAsync();
        var settings = scenario.Settings;
        var limit = AccountLoginCacheSettings.MaximumTtlSeconds;
        Assert.Equal(31_536_000, limit);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => settings.SaveAsync(new(limit + 1), "test", default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => settings.SaveAsync(new(0), "test", default));

        var auth = scenario.Authenticator;
        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        Assert.NotNull(scenario.Cache.Read(Key).Account);
        await settings.SaveAsync(new(limit), "test", default);
        Assert.Null(scenario.Cache.Read(Key).Account);

        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        await using (var db = new SqliteConnection($"Data Source={scenario.CacheFile};Pooling=False"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT group_concat(name, ',') FROM pragma_table_info('login_entries')";
            Assert.Equal("key,value", await command.ExecuteScalarAsync());
            command.CommandText = "SELECT group_concat(key, ',') FROM json_each((SELECT value FROM login_entries WHERE key = $key))";
            command.Parameters.AddWithValue("$key", Key);
            Assert.Equal("AccountId,PasswordHash,ExpiresAt", await command.ExecuteScalarAsync());
            command.CommandText = "SELECT json_extract(value, '$.ExpiresAt') FROM login_entries WHERE key = $key";
            var remaining = DateTimeOffset.FromUnixTimeMilliseconds((long)(await command.ExecuteScalarAsync())!) - DateTimeOffset.UtcNow;
            Assert.InRange(remaining.TotalSeconds, limit - 10, limit);
            command.CommandText = "UPDATE login_entries SET value = json_set(value, '$.ExpiresAt', 0) WHERE key = $key";
            await command.ExecuteNonQueryAsync();
            Assert.Null(scenario.Cache.Read(Key).Account);
        }

        await settings.StopAsync(default);
        await settings.StartAsync(default);
        Assert.Equal(new AccountLoginCacheSettingsView(limit, true), await settings.ReadAsync(default));
        Assert.Null(scenario.Cache.Read(Key).Account);
        Assert.Equal(scenario.AccountId, await auth.AuthenticateMailboxAsync(Address, OldPassword, default));
        Assert.NotNull(scenario.Cache.Read(Key).Account);
    }

    [Fact]
    public async Task StartupReplacesLegacyLoginCacheTables()
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.Cache.StopAsync(default);
        await using (var db = new SqliteConnection($"Data Source={scenario.CacheFile};Pooling=False"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = """
                DROP TABLE login_entries;
                CREATE TABLE login_entries (key TEXT PRIMARY KEY, account_id TEXT NOT NULL, domain_id TEXT NOT NULL,
                    password_hash TEXT NOT NULL, expires_at INTEGER NOT NULL);
                INSERT INTO login_entries VALUES ('account_login:old@example.test', 'account', 'domain', 'hash', 0);
                CREATE TABLE cache_state (id INTEGER PRIMARY KEY, generation INTEGER NOT NULL);
                INSERT INTO cache_state VALUES (1, 10);
                """;
            await command.ExecuteNonQueryAsync();
        }

        await scenario.Settings.StartAsync(default);

        await using var migrated = new SqliteConnection($"Data Source={scenario.CacheFile};Pooling=False");
        await migrated.OpenAsync();
        await using var check = migrated.CreateCommand();
        check.CommandText = "SELECT group_concat(name, ',') FROM (SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name)";
        Assert.Equal("login_entries,login_policy", await check.ExecuteScalarAsync());
        check.CommandText = "SELECT group_concat(name, ',') FROM pragma_table_info('login_entries')";
        Assert.Equal("key,value", await check.ExecuteScalarAsync());
        check.CommandText = "SELECT group_concat(key, ',') FROM login_entries";
        Assert.Equal("generation", await check.ExecuteScalarAsync());
        Assert.Equal(scenario.AccountId, await scenario.Authenticator.AuthenticateMailboxAsync(Address, OldPassword, default));
        Assert.NotNull(scenario.Cache.Read(Key).Account);
    }

    [Fact]
    public Task LegacyPasswordIsUpgradedBeforeItCanBeCached() => VerifyUpgradeAndResetAsync();

    private static async Task VerifyUpgradeAndResetAsync()
    {
        var oldHasher = new PasswordHasher<object>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2
        }));
        var hash = oldHasher.HashPassword(new object(), OldPassword);
        await using var scenario = await Scenario.CreateAsync(hash);
        await scenario.Settings.SaveAsync(new(60), "test", default);
        var key = "account_login:" + scenario.Address;
        Assert.Equal(scenario.AccountId, await scenario.Authenticator.AuthenticateMailboxAsync(scenario.Address, OldPassword, default));
        Assert.Null(scenario.Cache.Read(key).Account);
        Assert.Equal(scenario.AccountId, await scenario.Authenticator.AuthenticateMailboxAsync(scenario.Address, OldPassword, default));
        Assert.NotEqual(hash, scenario.Cache.Read(key).Account!.PasswordHash);
        await scenario.Other.GetRequiredService<AdminApplicationService>()
            .SetAccountPasswordAsync(scenario.AccountId, NewPassword, "test", default);
        Assert.Null(await scenario.Authenticator.AuthenticateMailboxAsync(scenario.Address, OldPassword, default));
        Assert.Equal(scenario.AccountId, await scenario.Authenticator.AuthenticateMailboxAsync(scenario.Address, NewPassword, default));
    }

    [Fact]
    public async Task IndependentSettingsWriterUpdatesEntriesAndRefillLifetime()
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.Authenticator.AuthenticateMailboxAsync(Address, OldPassword, default);
        Assert.NotNull(scenario.Cache.Read(Key).Account);
        await scenario.Other.GetRequiredService<AccountLoginCacheSettingsService>().SaveAsync(new(1), "test", default);
        Assert.Null(scenario.Cache.Read(Key).Account);
        await scenario.Authenticator.AuthenticateMailboxAsync(Address, OldPassword, default);
        Assert.NotNull(scenario.Cache.Read(Key).Account);
        await Task.Delay(1100);
        Assert.Null(scenario.Cache.Read(Key).Account);
    }

    private sealed class UnavailableFactory : IDbContextFactory<MailDbContext>
    {
        public MailDbContext CreateDbContext() => throw new InvalidOperationException("Unexpected business database access.");
    }

    private sealed class Scenario(string path, ServiceProvider host, ServiceProvider other, string domainName) : IAsyncDisposable
    {
        public ServiceProvider Other { get; } = other;
        public AccountLoginCache Cache => host.GetRequiredService<AccountLoginCache>();
        public AccountLoginCacheSettingsService Settings => host.GetRequiredService<AccountLoginCacheSettingsService>();
        public string CacheFile => Path.Combine(path, "cache", "cache.db");
        public ICredentialService Credentials => host.GetRequiredService<ICredentialService>();
        public IAccountAuthenticator Authenticator => host.GetRequiredService<IAccountAuthenticator>();
        public long AccountId { get; private set; }
        public string Address => "alice@" + domainName;

        public static async Task<Scenario> CreateAsync(string? hash = null)
        {
            var path = Path.Combine(Path.GetTempPath(), "mailserver-login-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            const string domainName = "example.test";
            var scenario = new Scenario(path, BuildProvider(path, true), BuildProvider(path, false), domainName);
            try
            {
                await using var db = await scenario.Other.GetRequiredService<IDbContextFactory<MailDbContext>>().CreateDbContextAsync();
                await db.Database.EnsureCreatedAsync();
                await scenario.Settings.StartAsync(default);
                var account = new MailAccount
                {
                    Domain = new MailDomain { Name = domainName },
                    LocalPart = "alice",
                    PasswordHash = hash ?? scenario.Credentials.HashPassword(OldPassword)
                };
                db.Accounts.Add(account);
                await db.SaveChangesAsync();
                scenario.AccountId = account.Id;
                return scenario;
            }
            catch
            {
                await scenario.DisposeAsync();
                throw;
            }
        }

        private static ServiceProvider BuildProvider(string path, bool runAll)
        {
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(path, "mail.db"),
                Pooling = false
            };
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite",
                ["ConnectionStrings:MailDatabase"] = connection.ConnectionString,
                ["RunAll:Enabled"] = runAll.ToString(),
                ["SecurityAssets:RootPath"] = Path.Combine(path, "security"),
                ["Storage:RootPath"] = Path.Combine(path, "messages")
            }).Build();
            return new ServiceCollection().AddLogging().AddMailServerInfrastructure(config)
                .AddSingleton(sp => new AccountLoginCache(config, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AccountLoginCache>>(), Path.Combine(path, "cache")))
                .BuildServiceProvider();
        }

        public async ValueTask DisposeAsync()
        {
            await Cache.StopAsync(default);
            await Other.DisposeAsync();
            await host.DisposeAsync();
            using var logs = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(path, "logs.db"), DefaultTimeout = 5, Pooling = true
            }.ConnectionString);
            SqliteConnection.ClearPool(logs);
            Directory.Delete(path, recursive: true);
        }
    }
}
