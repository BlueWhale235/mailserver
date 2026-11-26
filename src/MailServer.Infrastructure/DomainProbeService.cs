using System.Data;
using System.Net;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace MailServer.Infrastructure;

public sealed class DomainDeliveryProbe
{
    public long DomainId { get; set; }
    public long MessageId { get; set; }
    public long DeliveryJobId { get; set; }
    public required string InternetMessageId { get; set; }
    public required string Sender { get; set; }
    public required string Recipient { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public long? ReplyMessageId { get; set; }
    public DateTimeOffset? RepliedAt { get; set; }
    public DeliveryStatus Status { get; set; }
    public string? Route { get; set; }
    public string? Stage { get; set; }
    public string? RemoteHost { get; set; }
    public string? RemoteAddress { get; set; }
    public string? TlsProtocol { get; set; }
    public string? TlsCipherSuite { get; set; }
    public string? SmtpStatusCode { get; set; }
    public string? SmtpResponse { get; set; }
}

public sealed record DomainProbeView(long MessageId, long DeliveryJobId, string Sender, string Recipient,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, long? ReplyMessageId, DateTimeOffset? RepliedAt,
    DeliveryStatus Status, DateTimeOffset? NextAttemptAt, bool QueueItemAvailable, string? Route,
    string? Stage, string? RemoteHost, string? RemoteAddress, string? TlsProtocol, string? TlsCipherSuite,
    string? SmtpStatusCode, string? SmtpResponse);

public sealed class DomainProbeCooldownException()
    : InvalidOperationException("同一域名每五分钟可以发送一封验收邮件。");

public sealed class DomainProbeService(IDbContextFactory<MailDbContext> dbFactory, IMessageContentStore contentStore,
    IClock clock, DeliveryWakeSignal deliveryWake, ILogger<DomainProbeService> logger)
{
    internal const string SourceType = "domain-probe";
    internal const string MessageIdPrefix = "mailserver-probe-";
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReplyWindow = TimeSpan.FromHours(24);

    public async Task<DomainProbeView?> GetLatestAsync(long domainId, CancellationToken token)
    {
        await using var db = await dbFactory.CreateDbContextAsync(token);
        if (!await db.Domains.AnyAsync(x => x.Id == domainId, token)) throw new KeyNotFoundException();
        var row = await (from probe in db.DomainDeliveryProbes.AsNoTracking()
                         where probe.DomainId == domainId
                         join job in db.DeliveryJobs.AsNoTracking() on probe.DeliveryJobId equals job.Id into jobs
                         from job in jobs.DefaultIfEmpty()
                         select new { Probe = probe, Job = job }).SingleOrDefaultAsync(token);
        return row is null ? null : ToView(row.Probe, row.Job);
    }

    public async Task<DomainProbeView> StartAsync(long domainId, string sender, string recipient, string actor,
        CancellationToken token)
    {
        var (senderAddress, senderDomain) = ParseAddress(sender);
        var (recipientAddress, recipientDomain) = ParseAddress(recipient);
        string domain;
        await using (var db = await dbFactory.CreateDbContextAsync(token))
            domain = await db.Domains.Where(x => x.Id == domainId && x.IsActive).Select(x => x.Name)
                .SingleOrDefaultAsync(token) ?? throw new KeyNotFoundException();
        if (senderDomain != domain) throw new FormatException("回信用邮箱必须属于当前域名。");
        if (senderDomain == recipientDomain) throw new FormatException("请选择站外测试收件人。");

        var messageId = $"{MessageIdPrefix}{Guid.NewGuid():N}@{domain}";
        var now = clock.UtcNow;
        using var message = new MimeMessage
        {
            From = { MailboxAddress.Parse(senderAddress) },
            To = { MailboxAddress.Parse(recipientAddress) },
            Subject = $"[{domain}] 邮件收发验收",
            MessageId = messageId,
            Date = now,
            Body = new TextPart("plain")
            {
                Text = $"这是 {domain} 的邮件收发测试。请使用当前收件地址直接回复本邮件，验证服务器能接收来自站外的回信。"
            }
        };
        message.Headers.Add("Auto-Submitted", "auto-generated");
        await using var content = new MemoryStream();
        await message.WriteToAsync(content, token);
        content.Position = 0;
        var descriptor = await contentStore.SaveAsync(content, token);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(
                db.Database.IsSqlite() ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, token);
            // Serialize starts for the domain across API nodes. SQLite already serializes writers.
            if (!db.Database.IsSqlite())
                await db.Domains.FromSqlInterpolated($"SELECT * FROM mail_domains WHERE Id = {domainId} FOR UPDATE")
                    .IgnoreQueryFilters().AsNoTracking().ToListAsync(token);
            if (!await db.Domains.AnyAsync(x => x.Id == domainId && x.IsActive && x.Name == domain, token))
                throw new KeyNotFoundException();
            var localPart = senderAddress[..senderAddress.LastIndexOf('@')];
            if (!await db.Accounts.AnyAsync(x => x.DomainId == domainId && x.LocalPart == localPart && x.IsEnabled, token))
                throw new FormatException("请选择此域名下已启用的邮箱作为回信地址。");
            if (await db.Domains.AnyAsync(x => x.Name == recipientDomain, token))
                throw new FormatException("请选择站外测试收件人。");

            // The MySQL schedule and probe dates use whole-second DATETIME values.
            // Flooring keeps the newly queued probe immediately eligible.
            var queuedAt = db.Database.IsSqlite()
                ? now
                : DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds());
            var previous = await db.DomainDeliveryProbes.SingleOrDefaultAsync(x => x.DomainId == domainId, token);
            if (previous is not null && previous.CreatedAt.Add(Cooldown) > queuedAt)
                throw new DomainProbeCooldownException();
            var stored = new StoredMessage
            {
                ContentKey = descriptor.Key, Size = descriptor.Size, ReceivedAt = now, EnvelopeFrom = senderAddress,
                InternetMessageId = messageId, InternetMessageIdHash = MessageIdLookup.Hash(messageId), SourceType = SourceType
            };
            var job = new DeliveryJob
            {
                Message = stored, Sender = senderAddress, Recipient = recipientAddress, RouteDomainId = domainId,
                CreatedAt = queuedAt, UpdatedAt = queuedAt, NextAttemptAt = queuedAt
            };
            var probe = new DomainDeliveryProbe
            {
                DomainId = domainId, MessageId = stored.Id, DeliveryJobId = job.Id, InternetMessageId = messageId,
                Sender = senderAddress, Recipient = recipientAddress, CreatedAt = queuedAt, ExpiresAt = queuedAt.Add(ReplyWindow),
                Status = DeliveryStatus.Pending
            };
            db.DeliveryJobs.Add(job);
            db.MessageRecipients.Add(new StoredMessageRecipient { Message = stored, Address = recipientAddress });
            if (previous is null) db.DomainDeliveryProbes.Add(probe);
            else
            {
                var entry = db.Entry(previous);
                entry.CurrentValues.SetValues(probe);
                // Replace every field even if a worker completed or a reply arrived after the read.
                entry.State = EntityState.Modified;
            }
            db.AuditRecords.Add(new AuditRecord
            {
                Actor = actor, Action = "domain.probe.send", Resource = $"domain:{domainId}", RelatedId = stored.Id.ToString()
            });
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            await db.FlushLocalLogsAsync();
            deliveryWake.Pulse();
            return ToView(probe, job);
        }
        catch
        {
            try { await contentStore.DeleteIfUnreferencedAsync(descriptor.Key, CancellationToken.None); }
            catch (Exception error) { logger.LogWarning(error, "Could not clean up rejected domain probe content."); }
            throw;
        }
    }

    internal static async Task RecordReplyAsync(MailDbContext db, MimeMessage message, InboundEnvelope envelope,
        MailAccount account, IReadOnlyList<string> originalRecipients, StoredMessage stored, CancellationToken token)
    {
        if (stored.SourceType != "smtp" || envelope.AuthenticatedUser is not null || string.IsNullOrEmpty(envelope.Sender)
            || message.InReplyTo is not { } reference || !reference.StartsWith(MessageIdPrefix, StringComparison.Ordinal))
            return;
        var deliveredTo = $"{account.LocalPart}@{account.Domain.Name}";
        if (!originalRecipients.Contains(deliveredTo, StringComparer.OrdinalIgnoreCase)) return;
        var autoSubmitted = message.Headers["Auto-Submitted"];
        if (!string.IsNullOrWhiteSpace(autoSubmitted) && !autoSubmitted.Equals("no", StringComparison.OrdinalIgnoreCase))
            return;

        var from = message.From.Mailboxes.Take(2).ToArray();
        if (from.Length != 1 || !from[0].Address.Equals(envelope.Sender, StringComparison.OrdinalIgnoreCase))
            return;
        await db.DomainDeliveryProbes.Where(x => x.DomainId == account.DomainId
            && x.InternetMessageId == reference && x.Sender == deliveredTo && x.Recipient == envelope.Sender
            && x.RepliedAt == null && x.CreatedAt <= stored.ReceivedAt && stored.ReceivedAt <= x.ExpiresAt)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ReplyMessageId, stored.Id)
                .SetProperty(x => x.RepliedAt, stored.ReceivedAt), token);
    }

    internal static async Task RecordOutboundAsync(MailDbContext db, DeliveryJob job, DeliveryDiagnostic? diagnostic,
        string? remoteHost, string? response, CancellationToken token)
    {
        var route = diagnostic?.Route;
        var stage = diagnostic?.Stage;
        var address = diagnostic?.RemoteAddress;
        var protocol = diagnostic?.TlsProtocol;
        var cipher = diagnostic?.TlsCipherSuite;
        var code = diagnostic?.SmtpStatusCode;
        await db.DomainDeliveryProbes.Where(x => x.DomainId == job.RouteDomainId && x.DeliveryJobId == job.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, job.Status)
                .SetProperty(x => x.Route, route)
                .SetProperty(x => x.Stage, stage)
                .SetProperty(x => x.RemoteHost, remoteHost)
                .SetProperty(x => x.RemoteAddress, address)
                .SetProperty(x => x.TlsProtocol, protocol)
                .SetProperty(x => x.TlsCipherSuite, cipher)
                .SetProperty(x => x.SmtpStatusCode, code)
                .SetProperty(x => x.SmtpResponse, response), token);
    }

    private static DomainProbeView ToView(DomainDeliveryProbe probe, DeliveryJob? job) => new(
        probe.MessageId, probe.DeliveryJobId, probe.Sender, probe.Recipient, probe.CreatedAt, probe.ExpiresAt,
        probe.ReplyMessageId, probe.RepliedAt, job?.Status ?? probe.Status,
        job?.Status is DeliveryStatus.Pending or DeliveryStatus.Deferred ? job.NextAttemptAt : null, job is not null,
        probe.Route, probe.Stage, probe.RemoteHost, probe.RemoteAddress, probe.TlsProtocol,
        probe.TlsCipherSuite, probe.SmtpStatusCode, probe.SmtpResponse);

    private static (string Address, string Domain) ParseAddress(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length > 254 || trimmed.Any(char.IsControl) || !MailboxAddress.TryParse(trimmed, out var mailbox)
            || !string.Equals(trimmed, mailbox.Address, StringComparison.OrdinalIgnoreCase)
            || !AddressParser.TrySplit(mailbox.Address, out var localPart, out var domain) || !domain.Contains('.')
            || Uri.CheckHostName(domain) != UriHostNameType.Dns || IPAddress.TryParse(domain, out _))
            throw new FormatException("请输入完整的邮箱地址。");
        return ($"{localPart}@{domain}", domain);
    }
}
