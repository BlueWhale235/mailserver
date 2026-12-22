using System.Net;
using System.Text;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace MailServer.Infrastructure;

/// <summary>
/// 入站邮件落库与分发服务。SMTP、插件发信和退信都会进入这里，保证规则和配额路径一致。
/// </summary>
public sealed partial class InboundMessageService(
    IDbContextFactory<MailDbContext> dbFactory,
    IMessageContentStore contentStore,
    MailRuleService rules,
    SentCopyService sentCopies,
    SrsService srs,
    IOptions<ForwardingOptions> forwardingOptions,
    IClock clock,
    ILogger<InboundMessageService> logger,
    ConfigurationSnapshotCache? configurationCache = null,
    DeliveryWakeSignal? deliveryWake = null,
    MailboxChangeSignal? mailboxChanges = null,
    ResourceRuntime? resources = null,
    SearchBackfillWakeSignal? searchWake = null,
    InboundAuthentication? authentication = null, MailDiskCache? disk = null) : IInboundMessageService
{
    private readonly ForwardingOptions _forwardingOptions = forwardingOptions.Value;
    private sealed record RecipientRoute(long? AccountId) : IRouteCacheEntry { public bool IsLocal => AccountId is not null; }

    public InboundMessageService(
        IDbContextFactory<MailDbContext> dbFactory,
        IMessageContentStore contentStore,
        ILogger<InboundMessageService> logger)
        : this(
            dbFactory,
            contentStore,
            new MailRuleService(dbFactory, Microsoft.Extensions.Logging.Abstractions.NullLogger<MailRuleService>.Instance),
            new SentCopyService(
                dbFactory,
                contentStore,
                Microsoft.Extensions.Options.Options.Create(new MailRulesOptions()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SentCopyService>.Instance),
            new SrsService(Microsoft.Extensions.Options.Options.Create(new ForwardingOptions())),
            Microsoft.Extensions.Options.Options.Create(new ForwardingOptions()),
            new SystemClock(),
            logger)
    {
    }

    public async Task<bool> IsLocalRecipientAsync(string address, CancellationToken cancellationToken)
    {
        if (!AddressParser.TrySplit(address, out var localPart, out var domainName)) return false;
        // SRS 回写地址视为本地可接收，避免转发退信被当作外部中继拒绝。
        if (localPart.StartsWith("srs0=", StringComparison.OrdinalIgnoreCase))
        {
            await using var srsDb = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (await srs.TryDecodeAsync(srsDb, address, cancellationToken) is not null) return true;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var key = $"routing:{localPart}@{domainName}";
        if (configurationCache?.TryRoute<RecipientRoute>(key) is { } route) return route.IsLocal;
        return (await ResolveRouteAsync(key, localPart, domainName, cancellationToken)).IsLocal;
    }

    private async Task<RecipientRoute> ResolveRouteAsync(string key, string localPart, string domainName, CancellationToken cancellationToken)
    {
        async Task<(RecipientRoute Value, long Size)> LoadAsync(CancellationToken token)
        {
            await using var db = await dbFactory.CreateDbContextAsync(token);
            var direct = db.Accounts.Where(x => x.LocalPart == localPart && x.Domain.Name == domainName
                && x.IsEnabled && x.Domain.IsActive).Select(x => (long?)x.Id);
            var aliases = db.Aliases.Where(x => x.SourceLocalPart == localPart && x.Domain.Name == domainName
                && x.Domain.IsActive && x.IsEnabled && x.Mode != MailAliasMode.Disabled
                && x.TargetAccountId != null && x.TargetAccount!.IsEnabled && x.TargetAccount.Domain.IsActive)
                .Select(x => x.TargetAccountId);
            var id = await direct.Concat(aliases).FirstOrDefaultAsync(token);
            return (new RecipientRoute(id), 128 + (localPart.Length + domainName.Length) * 2L);
        }
        return configurationCache is null ? (await LoadAsync(cancellationToken)).Value
            : await configurationCache.GetAsync(key, ConfigurationScopes.Routing,
                LoadAsync, cancellationToken, TimeSpan.FromSeconds(10));
    }

    public async Task<InboundAcceptance> AcceptAsync(
        InboundEnvelope envelope,
        Stream content,
        CancellationToken cancellationToken)
    {
        using var performance = PerformanceTelemetry.Operation("smtp", "message.accept");
        logger.LogInformation(
            "Inbound message received from {RemoteAddress}: sender={Sender}, recipientCount={RecipientCount}, authenticatedUser={AuthenticatedUser}, helo={HeloName}.",
            envelope.RemoteAddress,
            envelope.Sender,
            envelope.Recipients.Count,
            envelope.AuthenticatedUser ?? string.Empty,
            envelope.HeloName);
        var acceptanceStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        using var heavyPermit = resources is not null ? await resources.HeavyBudget.AcquireAsync(HeavyOperationRole.Inbound, cancellationToken) : null;
        var startPosition = content.CanSeek ? content.Position : 0;
        var descriptor = await contentStore.SaveAsync(content, cancellationToken);
        try
        {
            var parsedMessage = MailRuleService.GetParsedMessage(content);
            // A successful spool rename closes the upload. Keep the replacement file alive
            // until all users of MimeKit's persistent part streams have finished.
            await using var published = parsedMessage is null && !content.CanRead
                ? await contentStore.OpenReadAsync(descriptor.Key, cancellationToken) : null;
            using var ownedMessage = parsedMessage is null
                ? await LoadMimeMessageWithFallbackAsync(published ?? content, published == null ? startPosition : 0,
                    descriptor, cancellationToken) : null;
            var mimeMessage = parsedMessage ?? ownedMessage!;
            var meeting = envelope.SourceType == null && (envelope.AuthenticatedAccountId.HasValue || envelope.SmtpPeer != null)
                ? MeetingContent.Read(mimeMessage).Meeting : null;
            // Verify once before taking mailbox locks. Never trust a received Authentication-Results header.
            string? externalGuest = null;
            if (meeting is { Method: "REPLY" } && envelope.AuthenticatedAccountId is null)
            {
                externalGuest = await MeetingService.VerifyExternalReplyAsync(authentication, envelope, mimeMessage, meeting, cancellationToken);
                if (externalGuest == null)
                    logger.LogInformation("External calendar reply did not pass identity checks. Delivering without RSVP update.");
            }
            const int maximumAttempts = 8;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var ruleEvaluation = MailRuleService.BeginEvaluationScope();
                    var receivedAt = clock.UtcNow;
                    await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                    var configurationVersions = await ReadDeliveryVersionsAsync(db, cancellationToken);
                    var storedMessage = new StoredMessage
                    {
                        ContentKey = descriptor.Key,
                        EnvelopeFrom = envelope.Sender,
                        InternetMessageId = mimeMessage.MessageId,
                        InternetMessageIdHash = MessageIdLookup.Hash(mimeMessage.MessageId),
                        SourceType = envelope.SourceType ?? (envelope.RemoteAddress == "local" ? "system" : "smtp"),
                        AuthenticatedAccountId = envelope.AuthenticatedAccountId,
                        AuthenticatedAccountName = envelope.AuthenticatedAccountId is null ? null : envelope.AuthenticatedUser,
                        SourceIp = IPAddress.TryParse(envelope.RemoteAddress, out _) ? envelope.RemoteAddress : null,
                        Size = descriptor.Size,
                        ReceivedAt = receivedAt
                    };
                    if (storedMessage.InternetMessageId is null
                        && AddressParser.TrySplit(envelope.Sender, out _, out var messageIdDomain)
                        && Uri.CheckHostName(messageIdDomain) == UriHostNameType.Dns)
                    {
                        storedMessage.InternetMessageId = $"{storedMessage.Id}@{messageIdDomain}";
                        storedMessage.InternetMessageIdHash = MessageIdLookup.Hash(storedMessage.InternetMessageId);
                    }
                    db.Messages.Add(storedMessage);
                    PerformanceTelemetry.Resource(messageId: storedMessage.Id);
                    foreach (var address in envelope.Recipients.Distinct(StringComparer.Ordinal))
                        db.MessageRecipients.Add(new StoredMessageRecipient { Message = storedMessage, Address = address });

                    var decodedEnvelopeSender = IsSrs(envelope.Sender)
                        ? await srs.TryDecodeAsync(db, envelope.Sender, cancellationToken) : null;
                    var forwardingTraces = await srs.ReadForwardingTracesAsync(
                        db,
                        mimeMessage.MessageId,
                        mimeMessage.Headers
                            .Where(header => header.Field.Equals(SrsService.ForwardingTraceHeader, StringComparison.OrdinalIgnoreCase))
                            .Select(header => header.Value),
                        cancellationToken);
                    var forwarding = new ForwardContext(
                        decodedEnvelopeSender?.OriginalSender ?? envelope.Sender,
                        Math.Max(
                            decodedEnvelopeSender?.ForwardDepth ?? 0,
                            forwardingTraces.Select(trace => trace.ForwardDepth).DefaultIfEmpty(0).Max()),
                        forwardingTraces.Select(trace => trace.RuleId).ToHashSet(),
                        new HashSet<long>(),
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    var counters = new DeliveryCounters();
                    // 收件人先展开成账号或外部地址，再按账号/地址分组，避免同一封信经多个别名重复投递。
                    var plan = forwarding.Plan;
                    var expandedRecipients = await ExpandRecipientsAsync(db, plan, envelope.Recipients, cancellationToken);

                    // Cold rule loading and recipient expansion stay outside the write transaction.
                    // Recheck versions after acquiring mailbox locks before using the results.
                    var sentCopyAccountId = envelope.AuthenticatedAccountId;
                    if (sentCopyAccountId is { } memberId
                        && !string.Equals(envelope.Sender, envelope.AuthenticatedUser, StringComparison.OrdinalIgnoreCase)
                        && AddressParser.TrySplit(envelope.Sender, out var senderLocalPart, out var senderDomain))
                    {
                        // Track the shared account before acquiring the account write locks.
                        var sharedAccount = await db.SharedMailboxMembers.Where(x => x.MemberAccountId == memberId
                                && x.MemberAccount.IsEnabled && x.SharedAccount.IsEnabled && x.SharedAccount.Domain.IsActive
                                && x.SharedAccount.LocalPart == senderLocalPart && x.SharedAccount.Domain.Name == senderDomain)
                            .Select(x => x.SharedAccount).SingleOrDefaultAsync(cancellationToken);
                        if (sharedAccount is not null) sentCopyAccountId = sharedAccount.Id;
                    }
                    await PlanDeliveriesAsync(db, plan, expandedRecipients, sentCopyAccountId, mimeMessage,
                        envelope, descriptor.Size, receivedAt, forwarding.Depth, cancellationToken);
                    await using var transaction = await BeginDeliveryAsync(db, plan, mimeMessage, attempt > 1, cancellationToken);
                    // Consume the claimed outbox row in the same transaction as local and external deliveries.
                    if (meeting is { Method: "REPLY" })
                        await MeetingService.TrackReplyAsync(db, envelope, mimeMessage, meeting, externalGuest, cancellationToken);
                    if (envelope.Interaction is { } change)
                        await MailInteraction.ApplyAsync(db, change, cancellationToken);
                    if (envelope.ScheduledClaim is { } scheduled && await db.MailInteractions
                        .Where(x => x.Key == scheduled.Key && x.Kind == WebmailOutbox.Kind && x.Version == scheduled.Version
                            && x.AccountId == envelope.AuthenticatedAccountId).ExecuteDeleteAsync(cancellationToken) != 1)
                        throw new InvalidOperationException("Scheduled message already processed.");
                    if (envelope.BounceClaim is { } claim && await db.BounceNotifications
                        .Where(x => x.Id == claim.Id && x.Claims == claim.Claim)
                        .ExecuteDeleteAsync(cancellationToken) != 1)
                        throw new BounceClaimLostException();
                    if (configurationVersions != await ReadDeliveryVersionsAsync(db, cancellationToken))
                        throw new DeliveryConfigurationChangedException();
                    await RevalidateAccountsAsync(db, cancellationToken);
                    await LoadFoldersAsync(db, plan, mimeMessage, cancellationToken);
                    foreach (var group in expandedRecipients.GroupBy(
                                 x => x.Account is null ? $"external:{x.Address}" : $"account:{x.Account.Id}",
                                 StringComparer.Ordinal))
                    {
                        var recipient = group.First();
                        if (recipient.Account is { } account)
                        {
                            if (!forwarding.DeliveredAccounts.Add(account.Id)) continue;
                            await DeliverLocallyAsync(
                                db,
                                storedMessage,
                                descriptor,
                                mimeMessage,
                                envelope,
                                account,
                                group.Select(x => x.OriginalAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                                receivedAt,
                                forwarding,
                                counters,
                                cancellationToken);
                            continue;
                        }

                        if (envelope.AuthenticatedUser is null && !recipient.AuthorizedRelay)
                        {
                            // 未认证入站只能给本地账号投递；别名转发产生的外部目标必须显式授权。
                            logger.LogInformation(
                                "Inbound message {MessageId} rejected for {Recipient}: unauthenticated relay is forbidden.",
                                storedMessage.Id,
                                recipient.Address);
                            throw new InvalidOperationException($"Unauthenticated relay to {recipient.Address} is forbidden.");
                        }

                        db.DeliveryJobs.Add(new DeliveryJob
                        {
                            Message = storedMessage,
                            Sender = envelope.Sender,
                            DsnOptions = envelope.DsnByRecipient?.GetValueOrDefault(recipient.OriginalAddress),
                            Recipient = recipient.Address,
                            RouteDomainId = recipient.RelayDomainId ?? plan.SenderDomainId
                        });
                        counters.Queued++;
                    }

                    if (plan.SentOwner is { } sentOwner)
                    {
                        QueueSentCopy(db, plan, sentOwner, storedMessage, mimeMessage, envelope, receivedAt);
                        if (plan.Outgoing is { } outgoingMatch)
                        {
                            // 发信规则的转发动作基于已认证账号的域，转发副本单独排队/投递，原收件人不受影响。
                            await ApplyOutgoingForwardingAsync(
                                db,
                                storedMessage,
                                mimeMessage,
                                envelope,
                                descriptor.Size,
                                receivedAt,
                                outgoingMatch,
                                forwarding,
                                counters,
                                cancellationToken);
                        }
                    }

                    if (counters.Local == 0 && counters.Queued == 0)
                        throw new InvalidOperationException("Message has no valid recipients.");

                    var changedMailboxes = db.ChangeTracker.Entries<MailboxMessage>()
                        .Where(entry => entry.State == EntityState.Added)
                        .Select(entry => entry.Entity.Mailbox?.Id ?? entry.Entity.MailboxId)
                        .Distinct().ToArray();
                    if (envelope.NotifyAccepted)
                        db.AcceptedEvents.Add(AcceptedEvent.Create(storedMessage.Id, envelope));
                    using (PerformanceTelemetry.Stage("mailbox.persist"))
                        await db.SaveChangesAsync(cancellationToken);
                    using (PerformanceTelemetry.Stage("mailbox.commit"))
                        await transaction.CommitAsync(cancellationToken);
                    searchWake?.Pulse();
                    disk?.QueueHeaders(descriptor.Key, storedMessage.EnvelopeFrom, mimeMessage.Headers);
                    if (counters.Queued > 0) deliveryWake?.Pulse();
                    foreach (var mailboxId in changedMailboxes) mailboxChanges?.Pulse(mailboxId);
                    logger.LogInformation(
                        "Inbound message {MessageId} accepted: localDeliveries={LocalDeliveries}, queuedDeliveries={QueuedDeliveries}, contentKey={ContentKey}.",
                        storedMessage.Id,
                        counters.Local,
                        counters.Queued,
                        descriptor.Key);
                    resources?.Telemetry.RecordCompletion(true, System.Diagnostics.Stopwatch.GetElapsedTime(acceptanceStarted));
                    return new InboundAcceptance(storedMessage.Id, descriptor.Key, counters.Local, counters.Queued);
                }
                catch (Exception conflict) when (attempt < maximumAttempts
                    && !cancellationToken.IsCancellationRequested
                    && (conflict is DeliveryConfigurationChangedException
                        || DatabaseFailurePolicy.IsMySqlRetryableConflict(conflict)))
                {
                    var delay = TimeSpan.FromMilliseconds(attempt * Random.Shared.Next(50, 101));
                    logger.LogInformation(
                        "Inbound database transaction conflicted; retrying attempt {Attempt} of {MaximumAttempts} after {DelayMilliseconds} ms.",
                        attempt + 1, maximumAttempts, delay.TotalMilliseconds);
                    using (PerformanceTelemetry.Stage("database.retry-conflict"))
                        await Task.Delay(delay, cancellationToken);
                }
            }
        }
        catch (Exception failure)
        {
            performance?.Fail(failure);
            // 只要事务失败，就尝试删除还没有任何数据库引用的内容文件，避免孤儿附件堆积。
            try
            {
                await contentStore.DeleteIfUnreferencedAsync(descriptor.Key, cancellationToken);
            }
            catch (Exception cleanupFailure) when (failure is MailboxQuotaExceededException or DomainQuotaExceededException
                && cleanupFailure is not OperationCanceledException)
            {
                logger.LogWarning(cleanupFailure, "Unable to clean up rejected quota message content {ContentKey}.", descriptor.Key);
            }
            throw;
        }
    }

    private static async Task<(long Routing, long Rules)> ReadDeliveryVersionsAsync(
        MailDbContext db, CancellationToken cancellationToken)
    {
        var versions = await db.ConfigurationVersions.AsNoTracking()
            .Where(x => x.Scope == ConfigurationScopes.Routing || x.Scope == ConfigurationScopes.Rules)
            .ToDictionaryAsync(x => x.Scope, x => x.Version, cancellationToken);
        return (versions.GetValueOrDefault(ConfigurationScopes.Routing),
            versions.GetValueOrDefault(ConfigurationScopes.Rules));
    }

    private sealed class DeliveryConfigurationChangedException : Exception;

    private async Task<MimeMessage> LoadMimeMessageWithFallbackAsync(
        Stream source, long start, ContentDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        using var performance = PerformanceTelemetry.Stage("mime.parse");
        var contentKey = descriptor.Key;
        var reusable = source.CanSeek && source.CanRead && source.Length - start == descriptor.Size;
        await using var stored = reusable ? null : await contentStore.OpenReadAsync(contentKey, cancellationToken);
        var parseStream = stored ?? source;
        var offset = reusable ? start : 0;
        var previous = reusable ? source.Position : 0;
        if (reusable) source.Position = offset;
        try
        {
            return await MimeMessage.LoadAsync(parseStream, persistent: reusable, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException)
        {
            // 某些客户端会发送非标准 MIME。降级为纯文本可保留原始内容并避免整封邮件丢失。
            logger.LogInformation(
                exception,
                "Inbound message content {ContentKey} could not be parsed as MIME; using body-only fallback.",
                contentKey);
            parseStream.Position = offset;
            using var reader = new StreamReader(parseStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken);
            return new MimeMessage { Body = new TextPart("plain") { Text = text } };
        }
        finally
        {
            if (reusable) source.Position = previous;
        }
    }

    private async Task DeliverLocallyAsync(
        MailDbContext db,
        StoredMessage storedMessage,
        ContentDescriptor descriptor,
        MimeMessage mimeMessage,
        InboundEnvelope envelope,
        MailAccount account,
        IReadOnlyList<string> originalRecipients,
        DateTimeOffset receivedAt,
        ForwardContext forwarding,
        DeliveryCounters counters,
        CancellationToken cancellationToken)
    {
        using var performance = PerformanceTelemetry.Stage("mailbox.deliver-local");
        if (!forwarding.Plan.Incoming.TryGetValue(DeliveryKey(account.Id, originalRecipients), out var match))
            throw new DeliveryConfigurationChangedException();
        var quota = MailboxWriteAccounting.CheckQuota(account, descriptor.Size);
        if (quota == QuotaAvailability.AccountExceeded)
            throw new MailboxQuotaExceededException($"{account.LocalPart}@{account.Domain.Name}");
        if (quota == QuotaAvailability.DomainExceeded)
            throw new DomainQuotaExceededException(account.Domain.Name, $"{account.LocalPart}@{account.Domain.Name}");

        var preferences = forwarding.Plan.Preference(account.Id);
        if (forwarding.Depth == 0 && preferences is not null)
            await preferences.QueueVacationAsync(db, account, envelope, mimeMessage, receivedAt, cancellationToken);
        var requestedMailbox = Destination(match, preferences?.Destination(mimeMessage));
        var mailbox = forwarding.Plan.Folder(account.Id, requestedMailbox);
        if (mailbox?.PendingDeletionJobId is not null) mailbox = null;
        if (mailbox is null && !requestedMailbox.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Incoming rule target mailbox {TargetMailbox} does not exist for account {AccountId}; falling back to INBOX.",
                requestedMailbox,
                account.Id);
            mailbox = forwarding.Plan.Folder(account.Id, "INBOX");
            if (mailbox?.PendingDeletionJobId is not null) mailbox = null;
        }

        if (mailbox is null)
        {
            mailbox = new Mailbox { Account = account, Name = "INBOX" };
            db.Mailboxes.Add(mailbox);
        }

        await MailboxService.EnsureUidNextAtLeastAsync(db, mailbox, cancellationToken);
        var item = new MailboxMessage
        {
            Mailbox = mailbox,
            Message = storedMessage,
            Uid = MailboxWriteAccounting.TakeUid(mailbox),
            ModSeq = ++mailbox.HighestModSeq,
            InternalDate = receivedAt
        };
        db.MailboxMessages.Add(item);
        await DomainProbeService.RecordReplyAsync(db, mimeMessage, envelope, account, originalRecipients,
            storedMessage, cancellationToken);
        MailboxWriteAccounting.ApplyQuotaDelta(account, descriptor.Size);
        db.QuotaLedger.Add(new QuotaLedgerEntry
        {
            IdempotencyKey = $"mailbox-message:add:{item.Id}",
            AccountId = account.Id,
            DomainId = account.DomainId,
            MailboxMessageId = item.Id,
            Operation = QuotaLedgerOperation.Add,
            Bytes = descriptor.Size
        });
        if (forwarding.Depth == 0 && envelope.Sender.Length > 0 && envelope.DsnByRecipient is { Count: > 0 })
        {
            foreach (var address in originalRecipients)
            {
                if (!envelope.DsnByRecipient.TryGetValue(address, out var raw) || !DsnRequest.Read(raw).Wants("SUCCESS")) continue;
                db.BounceNotifications.Add(new BounceNotification
                {
                    Sender = envelope.Sender, Recipient = address, JobId = SnowflakeIds.NewId(),
                    DeliveryAttempt = 1, Reason = "Delivered", Kind = DeliveryNotificationKind.Delivered, DsnOptions = raw
                });
            }
        }
        counters.Local++;
        logger.LogInformation(
            "Inbound message {MessageId} delivered locally to account {AccountId}: originalRecipients={OriginalRecipients}, mailbox={Mailbox}, uid={Uid}.",
            storedMessage.Id,
            account.Id,
            string.Join(',', originalRecipients),
            mailbox.Name,
            item.Uid);

        if (match is null || forwarding.Depth >= Math.Clamp(_forwardingOptions.MaxHops, 1, 20)
            || !forwarding.ExecutedRules.Add(match.RuleId))
            return;

        foreach (var target in ForwardTargets(match))
        {
            if (originalRecipients.Contains(target, StringComparer.OrdinalIgnoreCase)
                || !forwarding.ForwardedTargets.Add(target))
                continue;
            try
            {
                var targetAccount = forwarding.Plan.Routes[target];
                var child = forwarding with { Depth = forwarding.Depth + 1 };
                if (targetAccount is not null)
                {
                    if (!forwarding.DeliveredAccounts.Add(targetAccount.Id)) continue;
                    await DeliverLocallyAsync(
                        db,
                        storedMessage,
                        descriptor,
                        mimeMessage,
                        envelope,
                        targetAccount,
                        [target],
                        receivedAt,
                        child,
                        counters,
                        cancellationToken);
                    continue;
                }

                var sender = string.IsNullOrWhiteSpace(forwarding.OriginalSender)
                    ? string.Empty
                    : srs.CreateAddress(db, account.Domain, forwarding.OriginalSender, child.Depth, receivedAt);
                db.DeliveryJobs.Add(new DeliveryJob
                {
                    Message = storedMessage,
                    Sender = sender,
                    Recipient = target,
                    RouteDomainId = account.DomainId,
                    OriginRuleId = match.RuleId,
                    ForwardDepth = child.Depth
                });
                counters.Queued++;
            }
            catch (Exception exception) when (exception is FormatException or InvalidOperationException or MailboxQuotaExceededException or DomainQuotaExceededException)
            {
                logger.LogWarning(
                    exception,
                    "Incoming rule {RuleId} could not forward message {MessageId} to {Target}; local delivery was retained.",
                    match.RuleId,
                    storedMessage.Id,
                    target);
            }
        }
    }

    /// <summary>
    /// 发信规则命中转发动作后，把同一封信额外投递给目标地址。
    /// 本地目标写入邮箱，外部目标进入投递队列；转发深度复用收信链路的 Hop 限制。
    /// </summary>
    private async Task ApplyOutgoingForwardingAsync(
        MailDbContext db,
        StoredMessage storedMessage,
        MimeMessage mimeMessage,
        InboundEnvelope envelope,
        long size,
        DateTimeOffset sentAt,
        MailRuleMatch match,
        ForwardContext forwarding,
        DeliveryCounters counters,
        CancellationToken cancellationToken)
    {
        if (forwarding.Depth >= Math.Clamp(_forwardingOptions.MaxHops, 1, 20)
            || !forwarding.ExecutedRules.Add(match.RuleId))
            return;
        foreach (var target in ForwardTargets(match))
        {
            if (envelope.Recipients.Contains(target, StringComparer.OrdinalIgnoreCase)
                || !forwarding.ForwardedTargets.Add(target))
                continue;
            try
            {
                var targetAccount = forwarding.Plan.Routes[target];
                if (targetAccount is not null)
                {
                    if (!forwarding.DeliveredAccounts.Add(targetAccount.Id)) continue;
                    await DeliverLocallyAsync(
                        db,
                        storedMessage,
                        new ContentDescriptor(storedMessage.ContentKey, size),
                        mimeMessage,
                        envelope,
                        targetAccount,
                        [target],
                        sentAt,
                        forwarding with { Depth = forwarding.Depth + 1 },
                        counters,
                        cancellationToken);
                    continue;
                }

                db.DeliveryJobs.Add(new DeliveryJob
                {
                    Message = storedMessage,
                    Sender = envelope.Sender,
                    Recipient = target,
                    RouteDomainId = forwarding.Plan.SenderDomainId,
                    OriginRuleId = match.RuleId,
                    ForwardDepth = forwarding.Depth + 1
                });
                counters.Queued++;
            }
            catch (Exception exception) when (exception is FormatException or InvalidOperationException or MailboxQuotaExceededException or DomainQuotaExceededException)
            {
                logger.LogWarning(
                    exception,
                    "Outgoing rule {RuleId} could not forward message {MessageId} to {Target}; the original submission was retained.",
                    match.RuleId,
                    storedMessage.Id,
                    target);
            }
        }
    }

    private static async Task<long?> ResolveOutboundRouteDomainIdAsync(
        MailDbContext db,
        string sender,
        CancellationToken cancellationToken)
    {
        if (!AddressParser.TrySplit(sender, out _, out var domain)) return null;
        return await db.Domains.Where(x => x.Name == domain)
            .Select(x => (long?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private void QueueSentCopy(MailDbContext db, DeliveryPlan plan, MailAccount account,
        StoredMessage storedMessage, MimeMessage mimeMessage, InboundEnvelope envelope, DateTimeOffset sentAt)
    {
        var match = plan.Outgoing;
        var targetMailboxName = match?.TargetMailboxName ?? "Sent";
        var targetExists = plan.Folder(account.Id, targetMailboxName) is { PendingDeletionJobId: null };
        if (!targetExists && !targetMailboxName.Equals("Sent", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Outgoing rule target mailbox {TargetMailbox} does not exist for account {AccountId}; falling back to Sent.",
                targetMailboxName,
                account.Id);
            targetMailboxName = "Sent";
        }

        if (plan.Folder(account.Id, "Sent") is null)
            db.Mailboxes.Add(new Mailbox { Account = account, Name = "Sent" });
        var copy = sentCopies.Queue(db, account, storedMessage, mimeMessage, targetMailboxName, match?.RuleId);
        if (envelope.SourceType is "webmail" or "meeting") copy.ReadyAt = sentAt;
    }

    private static bool IsSrs(string address) =>
        AddressParser.TrySplit(address, out var local, out _) && local.StartsWith("srs0=", StringComparison.Ordinal);

    private async Task<IReadOnlyList<ExpandedRecipient>> ExpandRecipientsAsync(
        MailDbContext db, DeliveryPlan plan, IReadOnlyList<string> recipients, CancellationToken cancellationToken)
    {
        using var performance = PerformanceTelemetry.Stage("routing.expand");
        var result = new List<ExpandedRecipient>(recipients.Count);
        foreach (var raw in recipients)
        {
            var address = AddressParser.NormalizeEnvelope(raw);
            var decoded = IsSrs(address) ? await srs.TryDecodeAsync(db, address, cancellationToken) : null;
            result.Add(new(raw, decoded?.OriginalSender ?? address, null, decoded is not null, decoded?.DomainId));
        }
        await ResolveBatchAsync(db, plan, result.Select(x => AddressParser.Normalize(x.Address)), cancellationToken);
        return result.Select(x => x with { Account = plan.Routes[AddressParser.Normalize(x.Address)] }).ToArray();
    }

    private sealed record ExpandedRecipient(
        string OriginalAddress,
        string Address,
        MailAccount? Account,
        bool AuthorizedRelay,
        long? RelayDomainId);

    private sealed record ForwardContext(
        string OriginalSender,
        int Depth,
        HashSet<long> ExecutedRules,
        HashSet<long> DeliveredAccounts,
        HashSet<string> ForwardedTargets)
    {
        public DeliveryPlan Plan { get; } = new();
    }

    private sealed class DeliveryCounters
    {
        public int Local { get; set; }
        public int Queued { get; set; }
    }

}
