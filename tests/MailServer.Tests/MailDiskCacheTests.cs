using System.Security.Cryptography;
using System.Text;
using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.Smtp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MailServer.Tests;

public sealed class MailDiskCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mail-cache-").FullName;
    private MailDiskCache Cache(int slots = 64) => new(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string,string?> { ["MailCache:MetadataSlots"] = slots.ToString(),
            ["MailCache:FileSlots"] = slots.ToString() }).Build(), _root);

    [Fact]
    public async Task RestartCollisionExpiryAndDamageAreMisses()
    {
        var disk = Cache(1);
        disk.Put("one", "subject");
        Assert.Equal("subject", Cache(1).Read<string>(["one"])["one"]);
        disk.Put("two", "other");
        Assert.Empty(disk.Read<string>(["one"]));
        Assert.Equal("other", disk.Read<string>(["one","two"])["two"]);
        await disk.SaveFileAsync("a", [1,2,3], default);
        Assert.Equal(new byte[] {1,2,3}, await Cache(1).ReadFileAsync("a", default));
        Assert.Null(await disk.ReadFileAsync("b", default));
        var file = Directory.GetFiles(Path.Combine(_root,"mime-v1")).Single();
        File.WriteAllBytes(file, [1,2]);
        Assert.Null(await disk.ReadFileAsync("a", default));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        disk.Trim();
        Assert.False(File.Exists(file));
        await disk.SaveFileAsync("big", new byte[MailDiskCache.FileLimit+1], default);
        Assert.Null(await disk.ReadFileAsync("big", default));
    }

    [Fact]
    public async Task ReservedPrefixInvisibleUntilAuthenticatedAndFinalHashMatches()
    {
        const string text = "Subject: hi\r\n\r\nbody\r\n";
        await using var connection = new SmtpConnection(new MemoryStream(Encoding.ASCII.GetBytes(text + ".\r\n")),
            TimeSpan.FromSeconds(5), 4096, _root);
        await using var input = await connection.ReadDataAsync(default, reserveAuthentication: true);
        var prepared = Assert.IsType<PreparedMessageContent>(input);
        Assert.Equal(text.Length, prepared.Length);
        Assert.Equal(0, prepared.Position);
        using var copy = new MemoryStream();
        await prepared.CopyToAsync(copy);
        Assert.Equal(text, Encoding.ASCII.GetString(copy.ToArray()));
        Assert.True(await prepared.FinishHeaderAsync("Authentication-Results: test; spf=pass\r\n", default));
        using var final = new MemoryStream();
        await prepared.CopyToAsync(final);
        Assert.Equal(final.Length, prepared.Descriptor.Size);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(final.ToArray())), prepared.Descriptor.Key);
        Assert.EndsWith("\r\n" + text, Encoding.ASCII.GetString(final.ToArray()));
    }

    [Fact]
    public async Task SparseUidRanksAndPageAnchorsChangeAfterExpunge()
    {
        SqliteNative.Initialize();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new TestMailDbContextFactory(new DbContextOptionsBuilder<MailDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var folder = new Mailbox { Name = "INBOX", Account = new MailAccount { LocalPart = "a", PasswordHash = "unused",
            Domain = new MailDomain { Name = "test.example" } } };
        var message = new StoredMessage { EnvelopeFrom = "example@test.example", ContentKey = new string('a',64) };
        for (var i = 1; i <= 650; i++)
            db.Add(new MailboxMessage { Mailbox = folder, Message = message, Uid = i * 2 });
        await db.SaveChangesAsync();
        var disk = Cache();
        var service = new MailboxService(factory, null!, null!, null!, disk: disk);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(600, Assert.Single(await service.FetchAsync(folder.Id, "300", false, default)).Uid);
            Assert.Equal(600, Assert.Single(await service.FetchAsync(folder.Id, "300", false, default)).Uid);
            Assert.Equal(300, Assert.Single(await service.FetchAsync(folder.Id, "600", true, default)).Sequence);
        }
        Assert.True(disk.Hits >= 1);
        (await db.MailboxMessages.SingleAsync(m => m.Uid == 2)).DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        Assert.Equal(602, Assert.Single(await service.FetchAsync(folder.Id, "300", false, default)).Uid);
        Assert.Equal(299, Assert.Single(await service.FetchAsync(folder.Id, "600", true, default)).Sequence);
    }

    [Fact]
    public async Task PersistentMimeDirectoryCanDecodeExactPartAfterRestart()
    {
        var builder = new MimeKit.BodyBuilder { TextBody = "plain" };
        var data = new byte[512 * 1024];
        RandomNumberGenerator.Fill(data);
        builder.Attachments.Add("large.bin", data);
        using var message = new MimeKit.MimeMessage { Body = builder.ToMessageBody() };
        using var raw = new MemoryStream();
        await message.WriteToAsync(raw);
        raw.Position = 0;
        using var parsed = await MimeKit.MimeMessage.LoadAsync(raw, persistent: true);
        var attachment = Assert.Single(parsed.Attachments);
        var metadata = MailServer.Api.WebmailGrpcService.Locate(attachment,
            new MailServer.Webmail.V1.Attachment { Id = "1.0" }, raw);
        Assert.True(metadata.Start > 0);
        Cache().Put("parts", new[] { metadata });
        var item = Assert.Single(Cache().Read<MailServer.Api.WebmailGrpcService.PartInfo[]>(["parts"])["parts"]);
        Assert.NotNull(item.Description("1.0"));
        Assert.Null(item.Description("2.0"));
        using var part = new MimeKit.MimeContent(new MimeKit.IO.BoundStream(raw, item.Start, item.End, true), item.Encoding);
        using var decoded = new MemoryStream();
        await part.DecodeToAsync(decoded);
        Assert.Equal(data, decoded.ToArray());
    }

    [Fact]
    public async Task HeaderQueuePersistsSenderFallbackAndRespectsDisabledConfiguration()
    {
        using var message = new MimeKit.MimeMessage { Subject = "hello" };
        message.Headers.RemoveAll(MimeKit.HeaderId.From);
        var disk = Cache();
        disk.QueueHeaders("digest", "sender", message.Headers);
        var key = MailDiskCache.HeaderKey("digest", "sender");
        var reader = Cache();
        for (var i = 0; i < 100 && reader.Read<MailDiskCache.Headers>([key]).Count == 0; i++)
            await Task.Delay(20);
        var headers = reader.Read<MailDiskCache.Headers>([key])[key];
        Assert.Equal("hello", headers.Subject);
        Assert.Equal("sender", headers.From);
        Assert.Empty(Cache(0).Read<MailDiskCache.Headers>([key]));
    }

    [Fact]
    public async Task ColdWebmailProcessReadsFiftyPersistedHeadersWithoutOpeningOriginals()
    {
        SqliteNative.Initialize();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new TestMailDbContextFactory(new DbContextOptionsBuilder<MailDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var folder = new Mailbox { Name = "INBOX", Account = new MailAccount { LocalPart = "a", PasswordHash = "unused",
            Domain = new MailDomain { Name = "test.example" } } };
        var disk = Cache(32768);
        for (var i = 1; i <= 50; i++)
        {
            var message = new StoredMessage { EnvelopeFrom = "a@test.example", ContentKey = i.ToString("x64") };
            db.Add(new MailboxMessage { Mailbox = folder, Message = message, Uid = i });
            disk.Put(MailDiskCache.HeaderKey(message.ContentKey, message.EnvelopeFrom),
                new MailDiskCache.Headers("cached " + i, message.EnvelopeFrom, "", ""));
        }
        await db.SaveChangesAsync();
        var restarted = Cache(32768);
        using var mailbox = new MailServer.Api.WebmailMailbox(factory, new NoOriginals(),
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MailServer.Api.WebmailMailbox>.Instance, restarted);
        var page = await mailbox.ReadPageAsync(folder.AccountId, new(folder.Id), 50, "", default);
        Assert.Equal(50, page.Messages.Count);
        Assert.Equal(50, restarted.Hits);
        Assert.All(page.Messages, m => Assert.StartsWith("cached ", m.Subject));
        await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => mailbox.ReadPageAsync(-1, new(folder.Id), 50, "", default));
    }

    private sealed class NoOriginals : IMessageContentStore
    {
        public Task<Stream> OpenReadAsync(string key, CancellationToken token) => throw new InvalidOperationException();
        public Task<ContentDescriptor> SaveAsync(Stream content, CancellationToken token) => throw new NotSupportedException();
        public Task DeleteIfUnreferencedAsync(string key, CancellationToken token) => throw new NotSupportedException();
    }

    [Fact]
    public async Task HistoricalIndexWarmsWithoutOpeningMimeAndPreservesTextHeaderMatches()
    {
        SqliteNative.Initialize();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new TestMailDbContextFactory(new DbContextOptionsBuilder<MailDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var folder = new Mailbox { Name = "INBOX", Account = new MailAccount { LocalPart = "a", PasswordHash = "unused",
            Domain = new MailDomain { Name = "test.example" } } };
        var stored = new StoredMessage { ContentKey = new string('b', 64), EnvelopeFrom = "sender@test.example" };
        db.Add(new MailboxMessage { Mailbox = folder, Message = stored, Uid = 7 });
        using var mime = new MimeKit.MimeMessage { Subject = "header-only", Body = new MimeKit.TextPart("plain") { Text = "中文邮件 here" } };
        db.Add(MessageSearchBackfillService.BuildRecord(stored.Id, mime));
        await db.SaveChangesAsync();
        var disk = Cache();
        Assert.True(await disk.TextIndex.WarmAsync(db, default));
        Assert.False(await disk.TextIndex.WarmAsync(db, default));
        var service = new MailboxService(factory, new NoOriginals(), null!, null!, disk: disk,
            searchOptions: Microsoft.Extensions.Options.Options.Create(new MessageSearchOptions()));
        Assert.Equal(new long[] { 7 }, await service.SearchAsync(folder.Id, "BODY 中文邮", true, default));
        Assert.Empty(await service.SearchAsync(folder.Id, "BODY header-only", true, default));
        Assert.Equal(new long[] { 7 }, await service.SearchAsync(folder.Id, "TEXT header-only", true, default));
        Assert.Equal(new long[] { 1 }, await service.SearchAsync(folder.Id, "BODY 中文", false, default));
    }

    [Fact]
    public void TrigramSearchMatchesLiteralTextAndFencesReplacements()
    {
        var index = Cache().TextIndex;
        var doc = new MessageSearchRecord { MessageId = 42, Complete = true, Status = "Ready",
            ParserVersion = MessageSearchBackfillService.ParserVersion, Body = "hello 中文邮件 a\"bc" };
        var item = new MailboxItem(11, 1, 1, "", 1, default, 1, "key", 42);
        index.Add(doc, item.ContentKey);
        Assert.Null(index.Find("中文"));
        foreach (var term in new[] { "中文邮", "a\"bc", "llo", "missing" })
        {
            using var matches = index.Find(term);
            Assert.NotNull(matches);
            Assert.Equal(doc.Body.Contains(term, StringComparison.Ordinal), matches.Resolve([item])[42]);
            Assert.Empty(matches.Resolve([item with { ContentKey = "another" }]));
        }
        using var old = index.Find("hello");
        index.Add(doc, "new");
        Assert.Empty(old!.Resolve([item with { ContentKey = "new" }]));
        index.Trim();
        using var fresh = index.Find("hello");
        Assert.True(fresh!.Resolve([item with { ContentKey = "new" }])[42]);
    }

    [Fact]
    public async Task BulkBodyReaderKeepsDotTransparencyAndPipelining()
    {
        var body = string.Concat(Enumerable.Repeat("test body line\r\n", 5000));
        var wire = "Subject: test\r\n\r\n" + body + "..dot\r\n.\r\nNOOP\r\n";
        await using var reader = new SmtpConnection(new MemoryStream(Encoding.ASCII.GetBytes(wire)), TimeSpan.FromSeconds(5), wire.Length);
        await using var input = await reader.ReadDataAsync(default);
        using var text = new StreamReader(input);
        Assert.Equal("Subject: test\r\n\r\n" + body + ".dot\r\n", await text.ReadToEndAsync());
        Assert.Equal("NOOP", await reader.ReadLineAsync(default));
    }

    [Fact]
    public void AuxiliaryBudgetsShrinkAndEvictWithoutExceedingProfile()
    {
        var budgets = new ResourceCacheBudget("all", new ConfigurationBuilder().Build());
        var allocation = budgets.Resize(16 << 20, true);
        Assert.Equal(16 << 20, allocation.TotalBytes);
        budgets.Headers.Put("test", "cached", 1024, 30);
        Assert.True(budgets.Headers.TryGetValue("test", out _));
        Assert.Equal(1024, budgets.AuxiliaryBytes);
        budgets.Resize(4096, true);
        Assert.False(budgets.Headers.TryGetValue("test", out _));
        Assert.Equal(0, budgets.AuxiliaryBytes);
    }

    public void Dispose()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder(LocalCacheFile.Connection(_root).ConnectionString)
            { Mode = SqliteOpenMode.ReadWriteCreate }.ConnectionString);
        SqliteConnection.ClearPool(connection);
        using var search = new SqliteConnection(new SqliteConnectionStringBuilder(LocalCacheFile.Connection(_root, "search.db").ConnectionString)
            { Mode = SqliteOpenMode.ReadWriteCreate }.ConnectionString);
        SqliteConnection.ClearPool(search);
        Directory.Delete(_root, true);
    }
}
