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

internal sealed record WebmailQuery(Guid? FolderId, string Keyword = "", string Subject = "",
    string From = "", string Recipient = "", DateTimeOffset? Since = null, DateTimeOffset? Before = null,
    bool? Unread = null)
{
    public bool ReadsHeaders => Keyword.Length > 0 || Subject.Length > 0 || From.Length > 0 || Recipient.Length > 0;
}

internal sealed class WebmailMailbox(
    IDbContextFactory<MailDbContext> dbFactory,
    IMessageContentStore contentStore,
    IDataProtectionProvider dataProtection,
    ILogger<WebmailMailbox> logger)
{
    private const string SeenFlag = " \\SEEN ";
    private const int SearchBatchSize = 128;
    private readonly IDataProtector _cursors = dataProtection.CreateProtector("MailServer.Webmail.v1.Cursor");

    public async Task<string> GetAddressAsync(Guid accountId, CancellationToken token)
    {
        await using var db = await dbFactory.CreateDbContextAsync(token);
        return await db.Accounts.Where(x => x.Id == accountId && x.IsEnabled && x.Domain.IsActive)
            .Select(x => x.LocalPart + "@" + x.Domain.Name).SingleOrDefaultAsync(token)
            ?? throw WebmailCredentials.Unauthorized();
    }

    public async Task<ContactSearchResponse> SearchContactsAsync(Guid accountId, string query, int offset, CancellationToken token)
    {
        const int pageSize = 20;
        if (offset is < 0 or > 10_000) throw Invalid("Invalid contact offset.");
        var term = query.ToLowerInvariant();
        await using var db = await dbFactory.CreateDbContextAsync(token);
        var domainId = db.Accounts.Where(account => account.Id == accountId).Select(account => account.DomainId);
        var contacts = await db.Accounts
            .Where(account => account.IsEnabled && account.Domain.IsActive && domainId.Contains(account.DomainId))
            .Where(account => term == "" || (account.LocalPart + "@" + account.Domain.Name).Contains(term))
            .OrderBy(account => account.LocalPart).ThenBy(account => account.Id)
            .Select(account => account.LocalPart + "@" + account.Domain.Name)
            .Skip(offset).Take(pageSize + 1).ToListAsync(token);
        var result = new ContactSearchResponse { HasMore = contacts.Count > pageSize && offset + pageSize <= 10_000 };
        result.Contacts.AddRange(contacts.Take(pageSize).Select(address => new Contact { Address = address }));
        return result;
    }

    public async Task<MessagePage> ReadPageAsync(Guid accountId, WebmailQuery filter,
        int pageSize, string cursor, CancellationToken token)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(filter)));
        var position = ReadCursor(cursor, accountId, fingerprint);
        var scanLimit = filter.ReadsHeaders ? SearchBatchSize : pageSize;
        await using var db = await dbFactory.CreateDbContextAsync(token);
        var messages = OwnedMessages(db, accountId);
        if (filter.FolderId is { } folderId)
        {
            if (!await db.Mailboxes.AnyAsync(x => x.Id == folderId && x.AccountId == accountId &&
                    x.PendingDeletionJobId == null, token))
                throw NotFound();
            messages = messages.Where(x => x.MailboxId == folderId);
        }
        if (filter.Since is { } since) messages = messages.Where(x => x.InternalDate >= since);
        if (filter.Before is { } before) messages = messages.Where(x => x.InternalDate < before);
        if (filter.Unread is { } unread)
            messages = messages.Where(x => (" " + x.Flags.ToUpper() + " ").Contains(SeenFlag) != unread);
        if (position is not null)
            messages = messages.Where(x => x.InternalDate < position.Date ||
                (x.InternalDate == position.Date && x.Id.CompareTo(position.Id) < 0));

        var rows = await SelectRows(messages.OrderByDescending(x => x.InternalDate).ThenByDescending(x => x.Id))
            .Take(scanLimit + 1).ToListAsync(token);
        var page = new MessagePage();
        var started = Stopwatch.GetTimestamp();
        var scanned = 0;
        foreach (var row in rows.Take(scanLimit))
        {
            var headers = await ReadHeadersAsync(row, token);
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

    public async Task<MessageRow> FindMessageAsync(Guid accountId, Guid messageId, CancellationToken token)
    {
        await using var db = await dbFactory.CreateDbContextAsync(token);
        return await SelectRows(OwnedMessages(db, accountId).Where(x => x.Id == messageId))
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
        Id = row.Id.ToString("D"),
        FolderId = row.FolderId.ToString("D"),
        FolderName = row.FolderName,
        Subject = Limit(headers.Subject, 2048),
        From = Limit(headers.From, 2048),
        To = Limit(headers.To, 2048),
        Cc = Limit(headers.Cc, 2048),
        InternalDate = Timestamp.FromDateTimeOffset(row.InternalDate),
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

    private static IQueryable<MailboxMessage> OwnedMessages(MailDbContext db, Guid accountId) =>
        db.MailboxMessages.Where(x => x.Mailbox.AccountId == accountId &&
            x.Mailbox.PendingDeletionJobId == null && x.DeletedAt == null);

    private static IQueryable<MessageRow> SelectRows(IQueryable<MailboxMessage> messages) =>
        messages.Select(x => new MessageRow(x.Id, x.MailboxId, x.Mailbox.Name, x.InternalDate, x.Flags,
            x.Message.Size, x.Message.ContentKey, x.Message.EnvelopeFrom));

    private async Task<MessageHeaders> ReadHeadersAsync(MessageRow row, CancellationToken token)
    {
        try
        {
            await using var content = await contentStore.OpenReadAsync(row.ContentKey, token);
            var headers = await new MimeParser(content, MimeFormat.Entity).ParseHeadersAsync(token);
            return MessageHeaders.Read(headers, row.EnvelopeFrom);
        }
        catch (Exception error) when (error is FormatException or FileNotFoundException or DirectoryNotFoundException)
        {
            logger.LogWarning("Webmail could not read MIME headers for mailbox copy {MessageId}.", row.Id);
            return new MessageHeaders("", row.EnvelopeFrom, "", "");
        }
    }

    private Position? ReadCursor(string cursor, Guid accountId, string fingerprint)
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

    private sealed record Position(Guid AccountId, string Fingerprint, DateTimeOffset Date, Guid Id);

    internal sealed record MessageRow(Guid Id, Guid FolderId, string FolderName, DateTimeOffset InternalDate,
        string Flags, long Size, string ContentKey, string EnvelopeFrom);

    internal sealed record MessageHeaders(string Subject, string From, string To, string Cc)
    {
        public static MessageHeaders Read(HeaderList headers, string envelopeFrom) =>
            new(headers[HeaderId.Subject] ?? "", headers[HeaderId.From] ?? envelopeFrom,
                headers[HeaderId.To] ?? "", headers[HeaderId.Cc] ?? "");
    }
}
