using System.Text;
using System.Text.Json;
using System.Net;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace MailServer.Infrastructure;

public sealed record OperationsMailQuery(string? MessageId, string? Sender, string? Recipient,
    string? AuthenticatedAccount, DateTimeOffset? From, DateTimeOffset? To,
    DeliveryStatus? DeliveryStatus, bool? Recycled, int Page = 1, int PageSize = 50);

public sealed record OperationsMailRow(long Id, string? InternetMessageId, string EnvelopeFrom,
    DateTimeOffset ReceivedAt, long Size, string? SourceType, string? AuthenticatedAccountName,
    string? SourceIp, int MailboxCopies, int RecycledCopies, int DeliveryJobs, int QuarantinedCopies);

public sealed record OperationsMailPage(IReadOnlyList<OperationsMailRow> Items, int TotalCount, int Page, int PageSize);
public sealed record OperationsDeliverySearchRow(long MessageId, string? InternetMessageId, long? JobId,
    string Sender, string? Recipient, DeliveryStatus? Status, int Attempts, string? LastError,
    DateTimeOffset? NextAttemptAt, DateTimeOffset UpdatedAt);
public sealed record OperationsMailboxCopy(long Id, long MailboxId, string MailboxName, string AccountAddress,
    long Uid, DateTimeOffset? DeletedAt);
public sealed record OperationsMailDetail(OperationsMailRow Message, IReadOnlyList<string> OriginalRecipients,
    IReadOnlyList<OperationsMailboxCopy> MailboxCopies, IReadOnlyList<string> DeliveryRecipients,
    IReadOnlyList<string> QuarantineRecipients, int OriginalRecipientCount, int MailboxCopyCount,
    int DeliveryRecipientCount, int QuarantineRecipientCount);
public sealed record OperationsRelatedPage<T>(IReadOnlyList<T> Items, int TotalCount, int Page, int PageSize);
public sealed record OperationsDeliveryRow(long Id, string Recipient, DeliveryStatus Status, int Attempts,
    string? LastError, DateTimeOffset CreatedAt);
public sealed record OperationsDeliveryPage(IReadOnlyList<OperationsDeliveryRow> Items, int TotalCount);
public sealed record OperationsAttemptRow(int AttemptNumber, bool Succeeded, bool PermanentFailure,
    string? RemoteHost, string? SmtpStatusCode, string? Response, DateTimeOffset CreatedAt);
public sealed record OperationsAttemptPage(IReadOnlyList<OperationsAttemptRow> Items, int TotalCount);
public sealed record OperationsRecipientDelivery(long Id, DeliveryStatus Status, int Attempts,
    DateTimeOffset? NextAttemptAt, string? LastError, long? OriginRuleId, OperationsAttemptRow? LatestAttempt,
    bool? BouncePending);
public sealed record OperationsRecipientTracking(string Address, bool OriginalRecipient, IReadOnlyList<QuarantineStatus> Quarantine,
    IReadOnlyList<OperationsMailboxCopy> MailboxCopies, IReadOnlyList<OperationsRecipientDelivery> Deliveries);
public sealed record OperationsMailContent(string FromHeader, string Subject, string Headers,
    string Text, bool Truncated, IReadOnlyList<string> Attachments);

public sealed class OperationsMailService(IDbContextFactory<MailDbContext> factory, IMessageContentStore contentStore)
{
    private static readonly SemaphoreSlim MimeGate = new(1, 1);
    private const int MaximumPreviewBytes = 256 * 1024;

    public async Task<OperationsMailPage> SearchAsync(OperationsMailQuery query, CancellationToken token)
    {
        var page = Math.Clamp(query.Page, 1, 100_000);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        await using var db = await factory.CreateDbContextAsync(token);
        var source = FilterMessages(db, query);
        var total = await source.CountAsync(token);
        var rows = await source.OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new OperationsMailRow(x.Id, x.InternetMessageId, x.EnvelopeFrom,
                x.ReceivedAt, x.Size, x.SourceType, x.AuthenticatedAccountName, x.SourceIp,
                db.MailboxMessages.IgnoreQueryFilters().Count(m => m.MessageId == x.Id && m.DeletedAt == null),
                db.MailboxMessages.IgnoreQueryFilters().Count(m => m.MessageId == x.Id && m.DeletedAt != null),
                db.DeliveryJobs.Count(j => j.MessageId == x.Id),
                db.QuarantineRecords.IgnoreQueryFilters().Count(q => q.MessageId == x.Id)))
            .ToArrayAsync(token);
        return new(rows, total, page, pageSize);
    }

    public async Task<OperationsRelatedPage<OperationsDeliverySearchRow>> SearchDeliveriesAsync(
        OperationsMailQuery query, long? id, long? jobId, string? error, CancellationToken token)
    {
        var page = Math.Clamp(query.Page, 1, 100_000);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        await using var db = await factory.CreateDbContextAsync(token);
        var messages = FilterMessages(db, query with { Sender = null, DeliveryStatus = null },
            exactLookup: id.HasValue || jobId.HasValue);
        var recipient = query.Recipient?.Trim();
        if (id is { } internalId) messages = messages.Where(x => x.Id == internalId);
        var deliveryJobs = db.DeliveryJobs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(recipient)) deliveryJobs = deliveryJobs.Where(j => j.Recipient == recipient);
        var source = from message in messages
                     join job in deliveryJobs on message.Id equals job.MessageId into jobs
                     from job in jobs.DefaultIfEmpty()
                     select new { Message = message, Job = job };
        if (jobId is { } deliveryId) source = source.Where(x => x.Job != null && x.Job.Id == deliveryId);
        if (query.DeliveryStatus is { } status) source = source.Where(x => x.Job != null && x.Job.Status == status);
        if (!string.IsNullOrWhiteSpace(query.Sender))
        {
            var sender = query.Sender.Trim();
            source = source.Where(x => x.Message.EnvelopeFrom == sender || (x.Job != null && x.Job.Sender == sender));
        }
        if (!string.IsNullOrWhiteSpace(error))
        {
            var term = error.Trim();
            source = source.Where(x => x.Job != null && x.Job.LastError != null && x.Job.LastError.Contains(term));
        }
        var total = await source.CountAsync(token);
        var rows = await source.OrderByDescending(x => x.Job != null ? x.Job.UpdatedAt : x.Message.ReceivedAt)
            .ThenByDescending(x => x.Message.Id).ThenByDescending(x => x.Job == null ? (long?)null : x.Job.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new OperationsDeliverySearchRow(x.Message.Id, x.Message.InternetMessageId,
                x.Job == null ? null : x.Job.Id, x.Job == null ? x.Message.EnvelopeFrom : x.Job.Sender,
                x.Job != null ? x.Job.Recipient : !string.IsNullOrEmpty(recipient) ? recipient
                    : db.MessageRecipients.Where(r => r.MessageId == x.Message.Id)
                        .OrderBy(r => r.Address).Select(r => r.Address).FirstOrDefault(),
                x.Job == null ? null : x.Job.Status,
                x.Job == null ? 0 : x.Job.Attempts, x.Job == null ? null : x.Job.LastError,
                x.Job == null ? null : x.Job.NextAttemptAt, x.Job == null ? x.Message.ReceivedAt : x.Job.UpdatedAt))
            .ToArrayAsync(token);
        return new(rows.Select(row => row with { LastError = DeliverySessionSummary.SanitizeResponse(row.LastError) })
            .ToArray(), total, page, pageSize);
    }

    private static IQueryable<StoredMessage> FilterMessages(MailDbContext db, OperationsMailQuery query,
        bool exactLookup = false)
    {
        IQueryable<StoredMessage> source = db.Messages.AsNoTracking();
        var id = MessageIdLookup.Normalize(query.MessageId);
        if (id is not null)
        {
            var hash = MessageIdLookup.Hash(id);
            source = source.Where(x => (x.InternetMessageIdHash == hash || x.InternetMessageIdHash == null)
                && (x.InternetMessageId == id || x.InternetMessageId == "<" + id + ">"));
        }
        else if (!exactLookup)
        {
            var since = query.From ?? DateTimeOffset.UtcNow.AddDays(-7);
            source = source.Where(x => x.ReceivedAt >= since);
        }
        if (query.From is { } from) source = source.Where(x => x.ReceivedAt >= from);
        if (query.To is { } to) source = source.Where(x => x.ReceivedAt <= to);
        if (!string.IsNullOrWhiteSpace(query.Sender)) source = source.Where(x => x.EnvelopeFrom == query.Sender.Trim());
        if (!string.IsNullOrWhiteSpace(query.AuthenticatedAccount))
            source = source.Where(x => x.AuthenticatedAccountName == query.AuthenticatedAccount.Trim());
        if (!string.IsNullOrWhiteSpace(query.Recipient))
        {
            var recipient = query.Recipient.Trim();
            source = source.Where(x => db.MessageRecipients.Any(r => r.MessageId == x.Id && r.Address == recipient)
                || db.DeliveryJobs.Any(j => j.MessageId == x.Id && j.Recipient == recipient)
                || db.MailboxMessages.IgnoreQueryFilters().Any(m => m.MessageId == x.Id
                    && m.Mailbox.Account.LocalPart + "@" + m.Mailbox.Account.Domain.Name == recipient)
                || db.QuarantineRecords.IgnoreQueryFilters().Any(q => q.MessageId == x.Id
                    && q.RecipientsJson.Contains("\"" + recipient + "\"")));
        }
        if (query.DeliveryStatus is { } status)
            source = source.Where(x => db.DeliveryJobs.Any(j => j.MessageId == x.Id && j.Status == status));
        if (query.Recycled is true)
            source = source.Where(x => db.MailboxMessages.IgnoreQueryFilters().Any(m => m.MessageId == x.Id && m.DeletedAt != null));
        else if (query.Recycled is false)
            source = source.Where(x => db.MailboxMessages.IgnoreQueryFilters().Any(m => m.MessageId == x.Id && m.DeletedAt == null));
        return source;
    }

    public async Task<OperationsMailDetail?> GetAsync(long id, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var message = await db.Messages.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new OperationsMailRow(x.Id, x.InternetMessageId, x.EnvelopeFrom,
                x.ReceivedAt, x.Size, x.SourceType, x.AuthenticatedAccountName, x.SourceIp,
                db.MailboxMessages.IgnoreQueryFilters().Count(m => m.MessageId == x.Id && m.DeletedAt == null),
                db.MailboxMessages.IgnoreQueryFilters().Count(m => m.MessageId == x.Id && m.DeletedAt != null),
                db.DeliveryJobs.Count(j => j.MessageId == x.Id),
                db.QuarantineRecords.IgnoreQueryFilters().Count(q => q.MessageId == x.Id)))
            .SingleOrDefaultAsync(token);
        if (message is null) return null;
        var originals = await GetRecipientsAsync(id, "original", 1, 50, token);
        var copies = await GetCopiesAsync(id, 1, 50, token);
        var delivery = await GetRecipientsAsync(id, "delivery", 1, 50, token);
        var quarantine = await GetRecipientsAsync(id, "quarantine", 1, 50, token);
        return new(message, originals!.Items, copies!.Items, delivery!.Items, quarantine!.Items,
            originals.TotalCount, copies.TotalCount, delivery.TotalCount, quarantine.TotalCount);
    }

    public async Task<OperationsRelatedPage<string>?> GetRecipientsAsync(long id, string kind, int page, int pageSize, CancellationToken token)
    {
        if (kind is not ("original" or "delivery" or "quarantine")) return null;
        page = Math.Clamp(page, 1, 100_000);
        pageSize = Math.Clamp(pageSize, 1, 100);
        await using var db = await factory.CreateDbContextAsync(token);
        if (!await db.Messages.AnyAsync(x => x.Id == id, token)) return null;
        if (kind == "quarantine")
        {
            var records = await db.QuarantineRecords.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.MessageId == id).Select(x => x.RecipientsJson).ToArrayAsync(token);
            var recipients = records.SelectMany(ReadQuarantineRecipients)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            return new(recipients.Skip((page - 1) * pageSize).Take(pageSize).ToArray(), recipients.Length, page, pageSize);
        }
        IQueryable<string> source = kind == "original"
            ? db.MessageRecipients.AsNoTracking().Where(x => x.MessageId == id).Select(x => x.Address)
            : db.DeliveryJobs.AsNoTracking().Where(x => x.MessageId == id).Select(x => x.Recipient).Distinct();
        var count = await source.CountAsync(token);
        var rows = await source.OrderBy(x => x).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(token);
        return new(rows, count, page, pageSize);
    }

    public async Task<OperationsRelatedPage<OperationsMailboxCopy>?> GetCopiesAsync(long id, int page, int pageSize, CancellationToken token)
    {
        page = Math.Clamp(page, 1, 100_000);
        pageSize = Math.Clamp(pageSize, 1, 100);
        await using var db = await factory.CreateDbContextAsync(token);
        if (!await db.Messages.AnyAsync(x => x.Id == id, token)) return null;
        var source = db.MailboxMessages.IgnoreQueryFilters().AsNoTracking().Where(x => x.MessageId == id);
        var count = await source.CountAsync(token);
        var rows = await source.OrderBy(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new OperationsMailboxCopy(x.Id, x.MailboxId, x.Mailbox.Name,
                x.Mailbox.Account.LocalPart + "@" + x.Mailbox.Account.Domain.Name, x.Uid, x.DeletedAt))
            .ToArrayAsync(token);
        return new(rows, count, page, pageSize);
    }

    public async Task<OperationsDeliveryPage?> GetDeliveriesAsync(long id, int page, int pageSize, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        if (!await db.Messages.AnyAsync(x => x.Id == id, token)) return null;
        var source = db.DeliveryJobs.AsNoTracking().Where(x => x.MessageId == id);
        var count = await source.CountAsync(token);
        var rows = await source.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Skip((Math.Clamp(page, 1, 100_000) - 1) * Math.Clamp(pageSize, 1, 100))
            .Take(Math.Clamp(pageSize, 1, 100))
            .Select(x => new OperationsDeliveryRow(x.Id, x.Recipient, x.Status, x.Attempts, x.LastError, x.CreatedAt))
            .ToArrayAsync(token);
        return new(rows, count);
    }

    public async Task<OperationsRelatedPage<OperationsRecipientTracking>?> GetRecipientTrackingAsync(
        long id, int page, int pageSize, CancellationToken token)
    {
        page = Math.Clamp(page, 1, 100_000);
        pageSize = Math.Clamp(pageSize, 1, 100);
        await using var db = await factory.CreateDbContextAsync(token);
        if (!await db.Messages.AnyAsync(x => x.Id == id, token)) return null;

        var originals = db.MessageRecipients.AsNoTracking().Where(x => x.MessageId == id)
            .Select(x => x.Address.ToLower());
        var copies = db.MailboxMessages.IgnoreQueryFilters().AsNoTracking().Where(x => x.MessageId == id)
            .Select(x => new
            {
                Copy = x,
                Address = (x.Mailbox.Account.LocalPart + "@" + x.Mailbox.Account.Domain.Name).ToLower()
            });
        var jobs = db.DeliveryJobs.AsNoTracking().Where(x => x.MessageId == id);
        var quarantinedRecords = await db.QuarantineRecords.AsNoTracking()
            .Where(x => x.MessageId == id).Select(x => new { x.RecipientsJson, x.Status }).ToArrayAsync(token);
        var quarantineByAddress = quarantinedRecords.SelectMany(record => ReadQuarantineRecipients(record.RecipientsJson)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => (Address: address.ToLowerInvariant(), record.Status)))
            .ToLookup(x => x.Address, x => x.Status, StringComparer.Ordinal);

        var addresses = originals.Union(copies.Select(x => x.Address)).Union(jobs.Select(x => x.Recipient.ToLower()));
        var skip = (page - 1) * pageSize;
        int totalCount;
        string[] pageAddresses;
        if (quarantineByAddress.Count == 0)
        {
            totalCount = await addresses.CountAsync(token);
            pageAddresses = await addresses.OrderBy(x => x).Skip(skip).Take(pageSize).ToArrayAsync(token);
        }
        else
        {
            // Quarantine recipients are stored as JSON. Merge their addresses before paging.
            var recipients = (await addresses.ToArrayAsync(token))
                .Union(quarantineByAddress.Select(x => x.Key), StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            totalCount = recipients.Length;
            pageAddresses = recipients.Skip(skip).Take(pageSize).ToArray();
        }
        if (pageAddresses.Length == 0) return new([], totalCount, page, pageSize);

        var originalOnPage = (await FilterAddresses(originals, x => x, pageAddresses).Distinct()
            .ToArrayAsync(token)).ToHashSet(StringComparer.Ordinal);
        var copiesOnPage = (await FilterAddresses(copies, x => x.Address, pageAddresses).OrderBy(x => x.Copy.Id)
            .Select(x => new OperationsMailboxCopy(x.Copy.Id, x.Copy.MailboxId, x.Copy.Mailbox.Name, x.Address,
                x.Copy.Uid, x.Copy.DeletedAt)).ToArrayAsync(token)).ToLookup(x => x.AccountAddress, StringComparer.Ordinal);
        var jobsOnPage = await FilterAddresses(jobs, x => x.Recipient.ToLower(), pageAddresses)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new
            {
                x.Id, Address = x.Recipient.ToLower(), x.Status, x.Attempts, x.NextAttemptAt, x.LastError, x.OriginRuleId,
                BouncePending = db.BounceNotifications.Where(b => b.JobId == x.Id && b.DeliveryAttempt == x.Attempts)
                    .Select(b => (bool?)(b.AvailableAt != null)).FirstOrDefault()
            }).ToArrayAsync(token);
        var jobIds = jobsOnPage.Select(x => x.Id).ToArray();
        var latestByJob = new Dictionary<long, OperationsAttemptRow>();
        if (jobIds.Length > 0)
        {
            // Attempt details live in the local log database. Capture at most one row per job.
            var latest = await db.DeliveryAttempts.AsNoTracking().Where(x => jobIds.Contains(x.DeliveryJobId))
                .GroupBy(x => x.DeliveryJobId)
                .Select(group => group.OrderByDescending(x => x.AttemptNumber).ThenByDescending(x => x.Id).First())
                .ToArrayAsync(token);
            foreach (var attempt in latest)
            {
                latestByJob.Add(attempt.DeliveryJobId, new(attempt.AttemptNumber, attempt.Succeeded,
                    attempt.PermanentFailure, attempt.RemoteHost, attempt.SmtpStatusCode,
                    DeliverySessionSummary.SanitizeResponse(attempt.Response), attempt.CreatedAt));
            }
        }
        var deliveriesOnPage = jobsOnPage.ToLookup(x => x.Address, x => new OperationsRecipientDelivery(
            x.Id, x.Status, x.Attempts, x.Status is DeliveryStatus.Pending or DeliveryStatus.Deferred ? x.NextAttemptAt : null,
            DeliverySessionSummary.SanitizeResponse(x.LastError), x.OriginRuleId, latestByJob.GetValueOrDefault(x.Id),
            x.Status == DeliveryStatus.Failed ? x.BouncePending : null), StringComparer.Ordinal);

        var rows = pageAddresses.Select(address => new OperationsRecipientTracking(address, originalOnPage.Contains(address),
            quarantineByAddress[address].Distinct().Order().ToArray(), copiesOnPage[address].ToArray(),
            deliveriesOnPage[address].ToArray())).ToArray();
        return new(rows, totalCount, page, pageSize);
    }

    private static IQueryable<T> FilterAddresses<T>(IQueryable<T> query, Expression<Func<T, string>> address,
        IReadOnlyList<string> pageAddresses)
    {
        // The MySQL provider cannot map a string collection parameter against these computed
        // address expressions. Build comparisons for the bounded page using typed string values.
        Expression predicate = Expression.Constant(false);
        foreach (var value in pageAddresses)
            predicate = Expression.OrElse(predicate, Expression.Equal(address.Body, Expression.Constant(value)));
        return query.Where(Expression.Lambda<Func<T, bool>>(predicate, address.Parameters));
    }

    public async Task<OperationsAttemptPage?> GetAttemptsAsync(long id, long jobId, int page, int pageSize, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        if (!await db.DeliveryJobs.AnyAsync(x => x.Id == jobId && x.MessageId == id, token)) return null;
        var source = db.DeliveryAttempts.AsNoTracking().Where(x => x.DeliveryJobId == jobId);
        var count = await source.CountAsync(token);
        var rows = await source
            .OrderBy(x => x.AttemptNumber)
            .Skip((Math.Clamp(page, 1, 100_000) - 1) * Math.Clamp(pageSize, 1, 100))
            .Take(Math.Clamp(pageSize, 1, 100))
            .Select(x => new OperationsAttemptRow(x.AttemptNumber, x.Succeeded, x.PermanentFailure,
                x.RemoteHost, x.SmtpStatusCode, x.Response, x.CreatedAt))
            .ToArrayAsync(token);
        return new(rows.Select(x => x with { Response = DeliverySessionSummary.SanitizeResponse(x.Response) }).ToArray(), count);
    }

    private static string[] ReadQuarantineRecipients(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    public async Task<string?> GetHeadersAsync(long id, string actor, CancellationToken token)
    {
        await using var stream = await OpenAuditedAsync(id, actor, "operations.mail.headers", token);
        return stream is null ? null : await AdminApplicationService.ReadMessageHeadersAsync(stream, token);
    }

    public async Task<OperationsMailContent?> GetContentAsync(long id, string actor, string action, CancellationToken token)
    {
        await using var stream = await OpenAuditedAsync(id, actor, action, token);
        if (stream is null) return null;
        await MimeGate.WaitAsync(token);
        try
        {
            var message = await MimeMessage.LoadAsync(stream, token);
            var html = message.HtmlBody;
            var text = message.TextBody ?? (html is null ? string.Empty : WebUtility.HtmlDecode(
                Regex.Replace(Regex.Replace(html, "<(script|style)\\b[^>]*>.*?</\\1>", " ",
                    RegexOptions.Singleline | RegexOptions.IgnoreCase), "<[^>]*>", " ", RegexOptions.Singleline)));
            var truncated = Encoding.UTF8.GetByteCount(text) > MaximumPreviewBytes;
            if (truncated) text = TruncateUtf8(text, MaximumPreviewBytes);
            var headers = string.Join("\r\n", message.Headers.Select(x => $"{x.Field}: {x.Value}"));
            if (Encoding.UTF8.GetByteCount(headers) > MaximumPreviewBytes)
                headers = TruncateUtf8(headers, MaximumPreviewBytes) + "\r\n[邮件头已截断]";
            return new(message.From.ToString(), message.Subject ?? string.Empty,
                headers, text, truncated, message.Attachments.Take(100)
                    .Select(x => x.ContentDisposition?.FileName ?? x.ContentType.Name ?? "附件").ToArray());
        }
        finally { MimeGate.Release(); }
    }

    public async Task<MailRulePreview?> PreviewRuleAsync(long messageId, long domainId, long? ruleId,
        MailRuleInput draft, string actor, MailRuleService rules, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var sample = await db.Messages.AsNoTracking().Where(x => x.Id == messageId)
            .Select(x => new { x.EnvelopeFrom, x.ReceivedAt, x.Size }).SingleOrDefaultAsync(token);
        if (sample is null) return null;
        var recipients = await db.MessageRecipients.AsNoTracking().Where(x => x.MessageId == messageId)
            .Select(x => x.Address).ToArrayAsync(token);
        await MimeGate.WaitAsync(token);
        try
        {
            await using var stream = await OpenAuditedAsync(messageId, actor, "operations.mail.rule-preview", token);
            if (stream is null) return null;
            using var message = await MimeMessage.LoadAsync(stream, token);
            var facts = MailRuleService.BuildFacts(message, sample.EnvelopeFrom, recipients, sample.Size, sample.ReceivedAt);
            return await rules.PreviewAsync(domainId, ruleId, draft, facts, token);
        }
        finally { MimeGate.Release(); }
    }

    public async Task<Stream?> OpenAuditedAsync(long id, string actor, string action, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var key = await db.Messages.AsNoTracking().Where(x => x.Id == id)
            .Select(x => x.ContentKey).SingleOrDefaultAsync(token);
        if (key is null) return null;
        Stream stream;
        try { stream = await contentStore.OpenReadAsync(key, token); }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
        db.AuditRecords.Add(new AuditRecord { Actor = actor, Action = action,
            Resource = $"message:{id}", RelatedId = id.ToString() });
        try { await db.SaveChangesAsync(token); }
        catch { await stream.DisposeAsync(); throw; }
        return stream;
    }

    private static string TruncateUtf8(string text, int maximumBytes)
    {
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var bytes = rune.Utf8SequenceLength;
            if (length + bytes > maximumBytes) break;
            length += bytes;
        }
        var count = 0;
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > length) break;
            count += rune.Utf16SequenceLength;
            used += rune.Utf8SequenceLength;
        }
        return text[..count];
    }
}
