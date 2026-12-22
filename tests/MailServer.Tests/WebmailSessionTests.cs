using Grpc.Core;
using MailServer.Api;
using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.Webmail.V1;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MailServer.Tests;

[Collection("Shared MySQL acceptance database")]
public sealed class WebmailSessionTests
{
    [Fact]
    public Task IndependentSessionsSurviveRestartAndAreRevokedOnAccountChanges() => VerifyAsync(null);

    [MySqlFact]
    public Task SessionChangesOnMySql()
    {
        var cs = Environment.GetEnvironmentVariable("MAILSERVER_TEST_MYSQL_CONNECTION")!;
        var builder = new MySql.Data.MySqlClient.MySqlConnectionStringBuilder(cs);
        if (!builder.Database.StartsWith("mailserver_acceptance", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Requires an isolated acceptance database.");
        builder.Database = "mailserver_acceptance_sessions_" + Guid.NewGuid().ToString("N")[..8];
        return VerifyAsync(builder.ConnectionString);
    }

    private static async Task VerifyAsync(string? mysql)
    {
        SqliteNative.Initialize();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var builder = new DbContextOptionsBuilder<MailDbContext>();
        if (mysql is null) builder.UseSqlite(connection);
        else builder.UseMySQL(mysql);
        var factory = new TestMailDbContextFactory(builder.Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var account = new MailAccount { Domain = new MailDomain { Name = "example.test" }, LocalPart = "alice", PasswordHash = "v1" };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        var options = new WebmailHosting { MaxSessions = 2 };
        WebmailSessions Server() => new(factory, options, new WebmailCredentials(new EphemeralDataProtectionProvider(), options),
            NullLogger<WebmailSessions>.Instance);
        var service = Server();
        Task<LoginResponse> Start(string name) => service.StartAsync(account.Id, account.PasswordHash, "alice@example.test",
            new MailServer.Webmail.V1.LoginRequest { DeviceName = name, DeviceId = name }, default);
        var first = await Start("Chrome");
        var second = await Start("Firefox");
        var a = WebmailSessions.Hash(first.Refresh);
        var b = WebmailSessions.Hash(second.Refresh);
        Assert.NotEqual(a, b);
        Assert.Equal(2, (await service.DevicesAsync(a, "", default)).Items.Count);
        service = Server();
        Assert.Equal(account.Id, (await service.RenewAsync(new RenewRequest { Refresh = first.Refresh }, default)).AccountId);
        var other = (await service.DevicesAsync(a, "", default)).Items.Single(x => !x.Current);
        await service.DevicesAsync(a, other.Id, default);
        await Assert.ThrowsAsync<RpcException>(() => service.ResolveAsync(b, false, default));
        Assert.Single((await service.DevicesAsync(a, "", default)).Items);
        account.IsEnabled = false;
        await db.SaveChangesAsync();
        account.IsEnabled = true;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<RpcException>(() => service.ResolveAsync(a, false, default));
        var third = await Start("Edge");
        account.PasswordHash = "v2";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<RpcException>(() => service.RenewAsync(new RenewRequest { Refresh = third.Refresh }, default));
        Assert.Empty(await db.MailInteractions.AsNoTracking().ToListAsync());
        var expired = await Start("Edge");
        await db.MailInteractions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, 0L));
        await Assert.ThrowsAsync<RpcException>(() => service.RenewAsync(new RenewRequest { Refresh = expired.Refresh, Active = true }, default));
        if (mysql != null) await db.Database.EnsureDeletedAsync();
    }
}