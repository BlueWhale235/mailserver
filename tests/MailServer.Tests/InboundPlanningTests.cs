using System.Data.Common;
using System.Text;
using MailServer.Domain;
using MailServer.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MailServer.Tests;

public sealed class InboundPlanningTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedDomainsAndAliasesBatchReadsPreserveOriginalRecipientsAndQuota(bool seekable)
    {
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var reads = new Reads();
        var factory = new TestMailDbContextFactory(new DbContextOptionsBuilder<MailDbContext>()
            .UseSqlite(connection).AddInterceptors(reads).Options);
        var recipients = new List<string>();
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            var domains = new[] { new MailDomain { Name = "a.test" }, new MailDomain { Name = "b.test" } };
            for (var n = 0; n < 24; n++)
            {
                var domain = domains[n % 2];
                var user = new MailAccount { LocalPart = $"u{n}", PasswordHash = "unused", Domain = domain };
                db.Add(new Mailbox { Account = user, Name = "INBOX" });
                db.Add(new MailAlias { Domain = domain, SourceLocalPart = $"alias{n}", TargetAccount = user });
                recipients.Add($"ALIAS{n}@{domain.Name}");
                if (n % 3 == 0) recipients.Add($"u{n}@{domain.Name}");
                if (n == 1) db.Add(new Mailbox { Account = user, Name = "Filed" });
                if (n is 1 or 2)
                    await new MailPreferences([new("rule", "Subject", "is", ["batch"],
                        n == 1 ? "Filed" : "Gone", true)], "", null, null).SaveAsync(db, user.Id, default);
            }
            await db.SaveChangesAsync();
        }
        var store = new Store();
        var service = new InboundMessageService(factory, store, NullLogger<InboundMessageService>.Instance);
        reads.Sql.Clear();
        using var source = new Input(seekable, Encoding.ASCII.GetBytes("ignoredSubject: batch\r\n\r\nhello"));
        source.Position = 7;
        var accepted = await service.AcceptAsync(new InboundEnvelope("from@other.test", recipients, null,
            "127.0.0.1", "test") { NotifyAccepted = seekable }, source, default);
        Assert.Equal(24, accepted.LocalDeliveries);
        Assert.Equal(0, accepted.QueuedDeliveries);
        Assert.Equal(source.Length, source.Position);
        Assert.Equal(seekable ? 0 : 1, store.Opens);
        Assert.Equal(2, reads.Count("mail_accounts"));
        Assert.Equal(1, reads.Count("mail_aliases"));
        Assert.Equal(1, reads.Count("mail_interactions"));
        Assert.Equal(3, reads.Count("mailboxes"));
        await using var verify = factory.CreateDbContext();
        if (seekable)
        {
            var notification = await verify.AcceptedEvents.SingleAsync();
            Assert.Equal(accepted.MessageId, notification.MessageId);
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<MailServer.PluginSdk.Smtp.MessageAcceptedContext>(notification.Payload);
            Assert.Equal(recipients, snapshot!.Recipients);
        }
        else Assert.Empty(await verify.AcceptedEvents.ToListAsync());
        Assert.Equal(recipients.Count, await verify.MessageRecipients.CountAsync());
        Assert.Equal(24, await verify.QuotaLedger.CountAsync());
        Assert.Equal(1, await verify.MailboxMessages.CountAsync(x => x.Mailbox.Name == "Filed"));
        Assert.Equal(23, await verify.MailboxMessages.CountAsync(x => x.Mailbox.Name == "INBOX"));
        Assert.All(await verify.Domains.ToListAsync(), x => Assert.Equal((source.Length - 7) * 12, x.UsedBytes));
    }

    private sealed class Reads : DbCommandInterceptor
    {
        public readonly List<string> Sql = [];
        public int Count(string table) => Sql.Count(x => x.StartsWith("SELECT", StringComparison.Ordinal)
            && x.Contains($"\nFROM \"{table}\"", StringComparison.Ordinal));
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken token = default)
        {
            Sql.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, data, result, token);
        }
    }

    private sealed class Input(bool seekable, byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => seekable;
    }

    private sealed class Store : IMessageContentStore
    {
        private byte[] bytes = [];
        public int Opens { get; private set; }
        public async Task<ContentDescriptor> SaveAsync(Stream content, CancellationToken token)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, token);
            bytes = buffer.ToArray();
            return new("key", bytes.Length);
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken token)
        {
            Opens++;
            return Task.FromResult<Stream>(new MemoryStream(bytes));
        }
        public Task DeleteIfUnreferencedAsync(string key, CancellationToken token) => Task.CompletedTask;
    }
}
