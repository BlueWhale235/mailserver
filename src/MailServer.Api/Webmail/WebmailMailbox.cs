using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.Webmail.V1;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace MailServer.Api;

internal sealed record WebmailQuery(long? FolderId, string Keyword = "", string Subject = "",
    string From = "", string Recipient = "", DateTimeOffset? Since = null, DateTimeOffset? Before = null,
    bool? Unread = null, bool Starred = false)
{
    public bool ReadsHeaders => Keyword.Length > 0 || Subject.Length > 0 || From.Length > 0 || Recipient.Length > 0;
}

internal sealed class WebmailMailbox(
    IDbContextFactory<MailDbContext> dbFactory,
    IMessageContentStore contentStore,
    IDataProtectionProvider dataProtection,
    ILogger<WebmailMailbox> logger, MailDiskCache? disk = null, ResourceRuntime? runtime = null) : IDisposable
{
    internal MailDiskCache? Disk => disk;
    internal readonly AsyncKeyedLock<string> Loads = new();
    private readonly BudgetCache _headers = runtime?.CacheBudgets.Headers ?? new(2 << 20);
    public Microsoft.Extensions.Caching.Memory.MemoryCacheStatistics? HeaderStats => _headers.GetCurrentStatistics();
    public void Dispose() { if (runtime == null) _headers.Dispose(); }
    private const string SeenFlag = " \\SEEN ";
    private const int SearchBatchSize = 128;
    private readonly IDataProtector _cursors = dataProtection.CreateProtector("MailServer.Webmail.v1.Cursor");

    public async Task<List<string>> SharedAddressesAsync(long accountId, CancellationToken token)
    {
        await using var db = await dbFactory.CreateDbContextAsync(token);
        return await Memberships(db, accountId)
            .OrderBy(x => x.SharedAccount.LocalPart)
            .Select(x => x.SharedAccount.LocalPart + "@" + x.SharedAccount.Domain.Name).ToListAsync(token);
    }

    private static IQueryable<SharedMailboxMember> Memberships(MailDbContext db, long accountId) =>
        db.SharedMailboxMembers.Where(x => x.MemberAccountId == accountId && x.MemberAccount.IsEnabled
            && x.SharedAccount.IsEnabled && x.SharedAccount.Domain.IsActive);

    private static IQueryable<Mailbox> SharedFolders(MailDbContext db, long accountId)
    {
        var shared = Memberships(db, accountId).Select(member => member.SharedAccountId);
        return db.Mailboxes.Where(folder => shared.Contains(folder.AccountId));
    }

    public async Task<List<Folder>> ListSharedFoldersAsync(long accountId, CancellationToken token)
    {
        await using var db = await dbFactory.CreateDbContextAsync(token);
        return await SharedFolders(db, accountId).OrderBy(x => x.Account.LocalPart).ThenBy(x => x.Name)
            .Select(x => new Folder { Id = x.Id, Name = x.Account.LocalPart + "@" + x.Account.Domain.Name + "/" + x.Name,
                TotalCount = x.MessageCount, UnreadCount = x.UnseenCount }).ToListAsync(token);
    }

    public async Task<string> GetAddressAsync(long accountId, CancellationToken token)
    {
        await using var db = await dbFactory.CreateDbContextAsync(token);
        return await db.Accounts.Where(x => x.Id == accountId && x.IsEnabled && x.Domain.IsActive)
            .Select(x => x.LocalPart + "@" + x.Domain.Name).SingleOrDefaultAsync(token)
            ?? throw WebmailCredentials.Unauthorized();
    }

    public async Task<MessagePage> ReadPageAsync(long accountId, WebmailQuery filter,
        int pageSize, string cursor, CancellationToken token)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(filter)));
        var position = ReadCursor(cursor, accountId, fingerprint);
        var scanLimit = filter.ReadsHeaders ? SearchBatchSize : pageSize;
        await using var db = await dbFactory.CreateDbContextAsync(token);
        var messages = AccessibleMessages(db, accountId);
        if (filter.FolderId is { } folderId)
        {
            if (!await db.Mailboxes.AnyAsync(x => x.Id == folderId && x.AccountId == accountId, token)
                && !await SharedFolders(db, accountId).AnyAsync(x => x.Id == folderId, token))
                throw NotFound();
            messages = messages.Where(x => x.MailboxId == folderId);
        }
        if (filter.Since is { } since) messages = messages.Where(x => x.InternalDate >= since);
        if (filter.Before is { } before) messages = messages.Where(x => x.InternalDate < before);
        if (filter.Starred) messages = messages.Where(x => (" " + x.Flags.ToUpper() + " ").Contains(@" \FLAGGED "));
        if (filter.Unread is { } unread)
            messages = messages.Where(x => (" " + x.Flags.ToUpper() + " ").Contains(SeenFlag) != unread);
        if (position is not null)
            messages = messages.Where(x => x.InternalDate < position.Date ||
                (x.InternalDate == position.Date && x.Id < position.Id));

        var rows = await SelectRows(messages.OrderByDescending(x => x.InternalDate).ThenByDescending(x => x.Id))
            .Take(scanLimit + 1).ToListAsync(token);
        var page = new MessagePage();
        var started = Stopwatch.GetTimestamp();
        var scanned = 0;
        var persisted = disk?.Read<MailDiskCache.Headers>(rows.Take(scanLimit)
            .Where(r => !_headers.TryGetValue((r.ContentKey, r.EnvelopeFrom), out _))
            .Select(r => MailDiskCache.HeaderKey(r.ContentKey, r.EnvelopeFrom)));
        foreach (var row in rows.Take(scanLimit))
        {
            var headers = await ReadHeadersAsync(row, persisted?.GetValueOrDefault(MailDiskCache.HeaderKey(row.ContentKey, row.EnvelopeFrom)), token);
            scanned++;
            if (!filter.ReadsHeaders || Matches(headers, filter))
                page.Messages.Add(Summarize(row, headers));
            if (page.Messages.Count == pageSize || Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
                break;
        }
        if (scanned < rows.Count)
        {
            var last = rows[scanned - 1];
            page.NextCursor = _cursors.Protect(JsonSerializer.Serialize(
                new Position(accountId, fingerprint, last.InternalDate, last.Id)));
        }
        return page;
    }

    public async Task<MessageRow> FindMessageAsync(long accountId, long messageId, CancellationToken token)
    {
        if (messageId <= 0) throw Invalid("A valid message ID is required.");
        await using var db = await dbFactory.CreateDbContextAsync(token);
        return await SelectRows(AccessibleMessages(db, accountId).Where(x => x.Id == messageId))
            .SingleOrDefaultAsync(token) ?? throw NotFound();
    }

    public async Task<Stream> OpenAsync(MessageRow row, CancellationToken token)
    {
        try { return await contentStore.OpenReadAsync(row.ContentKey, token); }
        catch (FileNotFoundException) { throw NotFound(); }
        catch (DirectoryNotFoundException) { throw NotFound(); }
    }

    public static MessageSummary Summarize(MessageRow row, MessageHeaders headers) => new()
    {
        Id = row.Id,
        FolderId = row.FolderId,
        FolderName = row.FolderName,
        MailboxAddress = row.OwnerAddress,
        Subject = Limit(headers.Subject, 2048),
        From = Limit(headers.From, 2048),
        To = Limit(headers.To, 2048),
        Cc = Limit(headers.Cc, 2048),
        InternalDate = Timestamp.FromDateTimeOffset(row.InternalDate),
        FlagColor = MailFlagColors.ReadForWebmail(row.Flags),
        Starred = row.Flags.Split(' ').Contains("\\Flagged", StringComparer.OrdinalIgnoreCase),
        Unread = !row.Flags.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains("\\Seen", StringComparer.OrdinalIgnoreCase),
        Size = row.Size
    };

    public static string Limit(string value, int length)
    {
        if (value.Length <= length) return value;
        return value[..(char.IsHighSurrogate(value[length - 1]) ? length - 1 : length)];
    }

    public static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
    public static RpcException NotFound() => new(new Status(StatusCode.NotFound, "Mailbox resource not found."));

    private static IQueryable<MailboxMessage> AccessibleMessages(MailDbContext db, long accountId)
    {
        var shared = SharedFolders(db, accountId).Select(x => x.Id);
        return db.MailboxMessages.Where(x => x.Mailbox.AccountId == accountId || shared.Contains(x.MailboxId));
    }

    private static IQueryable<MessageRow> SelectRows(IQueryable<MailboxMessage> messages) =>
        messages.Select(x => new MessageRow(x.Id, x.Uid, x.MailboxId, x.Mailbox.AccountId,
            x.Mailbox.Account.LocalPart + "@" + x.Mailbox.Account.Domain.Name, x.Mailbox.Name, x.InternalDate, x.Flags,
            x.Message.Size, x.Message.ContentKey, x.Message.EnvelopeFrom));

    private async Task<MessageHeaders> ReadHeadersAsync(MessageRow row, MailDiskCache.Headers? saved, CancellationToken token)
    {
        try
        {
            // Authorization, flags, counts and paging are always read from the live mailbox.
            var key = (row.ContentKey, row.EnvelopeFrom);
            if (_headers.TryGetValue(key, out var cached) && cached is MessageHeaders hit) return hit;
            using var lease = await Loads.AcquireAsync(row.ContentKey, token);
            if (_headers.TryGetValue(key, out cached) && cached is MessageHeaders second) return second;
            if (saved is null)
            {
                await using var content = await contentStore.OpenReadAsync(row.ContentKey, token);
                var headers = await new MimeParser(content, MimeFormat.Entity).ParseHeadersAsync(token);
                saved = MailDiskCache.Headers.Read(headers, row.EnvelopeFrom);
                disk?.QueueHeaders(row.ContentKey, row.EnvelopeFrom, saved);
            }
            var value = new MessageHeaders(saved.Subject, saved.From, saved.To, saved.Cc);
            var size = 256L + 2L * (row.ContentKey.Length + row.EnvelopeFrom.Length + value.Subject.Length +
                value.From.Length + value.To.Length + value.Cc.Length);
            if (size <= 65536)
            {
                _headers.Put(key, value, size, 600);
            }
            return value;
        }
        catch (Exception error) when (error is FormatException or FileNotFoundException or DirectoryNotFoundException)
        {
            logger.LogWarning("Webmail could not read MIME headers for mailbox copy {MessageId}.", row.Id);
            return new MessageHeaders("", row.EnvelopeFrom, "", "");
        }
    }

    private Position? ReadCursor(string cursor, long accountId, string fingerprint)
    {
        if (cursor.Length == 0) return null;
        if (cursor.Length > 1024) throw Invalid("Invalid page cursor.");
        try
        {
            var value = JsonSerializer.Deserialize<Position>(_cursors.Unprotect(cursor));
            if (value?.AccountId == accountId && value.Fingerprint == fingerprint) return value;
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
        {
            // A malformed or altered cursor cannot select a page.
        }
        throw Invalid("Invalid page cursor.");
    }

    private static bool Matches(MessageHeaders headers, WebmailQuery filter) =>
        (Contains(headers.Subject, filter.Keyword) || Contains(headers.From, filter.Keyword)
            || Contains(headers.To, filter.Keyword) || Contains(headers.Cc, filter.Keyword))
        && Contains(headers.Subject, filter.Subject)
        && Contains(headers.From, filter.From)
        && (Contains(headers.To, filter.Recipient) || Contains(headers.Cc, filter.Recipient));

    private static bool Contains(string text, string query) =>
        query.Length == 0 || text.Normalize(NormalizationForm.FormKC).Contains(query, StringComparison.OrdinalIgnoreCase);

    private sealed record Position(long AccountId, string Fingerprint, DateTimeOffset Date, long Id);

    internal sealed record MessageRow(long Id, long Uid, long FolderId, long OwnerId, string OwnerAddress, string FolderName, DateTimeOffset InternalDate,
        string Flags, long Size, string ContentKey, string EnvelopeFrom);

    internal sealed record MessageHeaders(string Subject, string From, string To, string Cc)
    {
        public static MessageHeaders Read(HeaderList headers, string envelopeFrom) =>
            new(headers[HeaderId.Subject] ?? "", headers[HeaderId.From] ?? envelopeFrom,
                headers[HeaderId.To] ?? "", headers[HeaderId.Cc] ?? "");
    }
}
