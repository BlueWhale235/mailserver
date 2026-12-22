using System.Globalization;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.Webmail.V1;
using MimeKit;

namespace MailServer.Api;

internal sealed partial class WebmailGrpcService
{
    private const int ComposeFilesLimit = 12 * 1024 * 1024;

    public override async Task<Empty> UpdateMessages(UpdateMessagesRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var token = context.CancellationToken;
        if (request.MessageIds.Count is < 1 or > 100 || request.Action is not ("read" or "unread" or "trash" or "junk" or "restore" or "star" or "unstar" or "color" or "purge") ||
            request.Action == "color" && !MailFlagColors.IsValid(request.FlagColor))
            throw WebmailMailbox.Invalid("Invalid mailbox operation.");

        var rows = new List<WebmailMailbox.MessageRow>();
        foreach (var id in request.MessageIds.Distinct())
            rows.Add(await mailbox.FindMessageAsync(user.AccountId, id, token));

        if (request.Action == "purge" && rows.Any(row => row.FolderName is not ("Trash" or "Junk")))
            throw WebmailMailbox.Invalid("Only deleted or junk mail may be purged.");
        foreach (var group in rows.GroupBy(row => row.FolderId))
        {
            var uids = string.Join(",", group.Select(row => Uid(row.Uid)));
            if (request.Action == "purge" || request.Action == "trash" && group.First().FolderName == "Drafts")
                await mailboxes.PurgeWebmailAsync(group.Key, uids, token);
            else if (request.Action == "read")
                await mailboxes.MarkSeenAsync(group.Key, group.Select(row => row.Id).ToArray(), token);
            else if (request.Action == "color")
                await mailboxes.SetFlagColorAsync(group.Key, group.Select(row => row.Id).ToArray(), request.FlagColor, token);
            else if (request.Action is "star" or "unstar")
                await mailboxes.StoreFlagsAsync(group.Key, uids, true, request.Action == "star" ? "+FLAGS" : "-FLAGS", [@"\Flagged"], token);
            else if (request.Action == "unread")
                await mailboxes.StoreFlagsAsync(group.Key, uids, true, "-FLAGS", [@"\Seen"], token);
            else
            {
                var destination = request.Action switch { "trash" => "Trash", "junk" => "Junk", _ => "INBOX" };
                if (group.First().FolderName.Equals(destination, StringComparison.OrdinalIgnoreCase)) continue;
                if (await mailboxes.SelectAsync(group.First().OwnerId, destination, token) is null) throw WebmailMailbox.NotFound();
                await mailboxes.CopyAsync(group.Key, uids, true, destination, true, token);
            }
        }
        return new Empty();
    }

    public override async Task<SubmitMessageResponse> SubmitMessage(SubmitMessageRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var token = context.CancellationToken;
        if (request.Subject.Length > 2048 || request.Subject.Any(char.IsControl) ||
            request.TextBody.Length > BodyLimit || request.HtmlBody.Length > 2 * BodyLimit ||
            request.Attachments.Count > 50 || request.Attachments.Sum(part => (long)part.Data.Length) > ComposeFilesLimit)
            throw WebmailMailbox.Invalid("The message exceeds Webmail limits.");

        var due = request.SendAt?.ToDateTimeOffset();
        if (!request.Draft && due <= DateTimeOffset.UtcNow) throw WebmailMailbox.Invalid("Scheduled time must be in the future.");
        using var message = new MimeMessage { Subject = request.Subject, Date = request.Draft ? DateTimeOffset.UtcNow : due ?? DateTimeOffset.UtcNow };
        if (request.Urgent)
        {
            message.Headers.Add("Importance", "high");
            message.Headers.Add("X-Priority", "1 (Highest)");
        }
        if (request.Draft && due.HasValue) message.Headers.Add("X-Webmail-Send-At", due.Value.ToString("O", CultureInfo.InvariantCulture));
        var from = user.Address;
        if (request.FromAddress.Length > 0 && !request.FromAddress.Equals(from, StringComparison.OrdinalIgnoreCase))
        {
            if (request.FromAddress.Length > 320 || !MailboxAddress.TryParse(request.FromAddress, out var identity)
                || !identity.Address.Equals(request.FromAddress, StringComparison.OrdinalIgnoreCase)
                || !await senderAuthorizer.IsAuthorizedSenderAsync(user.AccountId, identity.Address, token))
                throw new RpcException(new Status(StatusCode.PermissionDenied, "This sender address is not authorized."));
            from = identity.Address;
        }
        message.From.Add(MailboxAddress.Parse(from));
        AddAddresses(message.To, request.To);
        AddAddresses(message.Cc, request.Cc);
        var blind = new InternetAddressList();
        AddAddresses(blind, request.Bcc);
        var recipients = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(blind.Mailboxes)
            .Select(address => address.Address).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (recipients.Length > 100 || !request.Draft && message.To.Count == 0)
            throw WebmailMailbox.Invalid("A valid recipient list is required.");

        WebmailMailbox.MessageRow? oldDraft = null;
        if (request.DraftId > 0)
        {
            try { oldDraft = await mailbox.FindMessageAsync(user.AccountId, request.DraftId, token); }
            catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.NotFound) { }
            if (oldDraft is null || !oldDraft.FolderName.Equals("Drafts", StringComparison.OrdinalIgnoreCase))
                throw new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Aborted, "Draft changed."));
        }

        var source = request.Source == 0 ? null : await mailbox.FindMessageAsync(user.AccountId, request.Source, token);
        await using var stream = source == null ? null : await mailbox.OpenAsync(source, token);
        using var original = stream == null ? null : await ReadMimeAsync(stream, token);
        if (request.Receipt && !request.Draft) message.Headers.Add("Disposition-Notification-To", from);
        var body = await BuildBodyAsync(new ComposeMail
        {
            Mode = request.Mode.Length == 0 ? "new" : request.Mode, Source = request.Source,
            Text = request.TextBody, Html = request.HtmlBody, Draft = request.Draft,
            Receipt = request.Receipt, PlainQuote = request.PlainQuote, Quote = request.Quote
        }, message, original, token);
        try
        {
            await AddComposeAttachmentsAsync(user.AccountId, request.Attachments, body, token);
            message.Body = body.ToMessageBody();
            if (request.Draft)
            {
                message.Bcc.AddRange(blind);
                await using var content = new MemoryStream();
                await message.WriteToAsync(content, token);
                content.Position = 0;
                var appended = await mailboxes.AppendAsync(oldDraft?.OwnerId ?? user.AccountId, "Drafts", content, [@"\Draft", @"\Seen"], null, token);
                await RetireDraftAsync(oldDraft, token);
                var saved = new SubmitMessageResponse { DraftId = appended.Item.Id };
                var parts = AttachmentParts(message.Body);
                for (var i = 0; i < parts.Length; ++i)
                    if (IsFileAttachment(parts[i])) saved.Attachments.Add(DescribeAttachment(parts[i], AttachmentId(saved.DraftId, i)));
                return saved;
            }

            var result = new SubmitMessageResponse();
            var recipientsByMessage = request.Separate ? recipients.Select(address => new[] { address }) : [recipients];
            foreach (var delivery in recipientsByMessage)
            {
                if (request.Separate)
                {
                    message.To.Clear();
                    message.Cc.Clear();
                    message.To.Add(MailboxAddress.Parse(delivery[0]));
                    message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId();
                }
                await using var content = new MemoryStream();
                await message.WriteToAsync(content, token);
                content.Position = 0;
                try
                {
                    if (due.HasValue)
                        await WebmailOutbox.EnqueueAsync(factory, user.AccountId, from, delivery, content.ToArray(), due.Value, token);
                    else await inbound.AcceptAsync(new InboundEnvelope(from, delivery, user.Address,
                        context.GetHttpContext().Connection.RemoteIpAddress?.ToString() ?? "local", "webmail", user.AccountId) { SourceType = "webmail" }, content, token);
                    result.SentCount++;
                }
                catch (Exception error) when (result.SentCount > 0 && error is not OperationCanceledException)
                {
                    logger.LogWarning(error, "Webmail separate send stopped after {SentCount} accepted messages.", result.SentCount);
                    result.PartiallySent = true;
                    return result;
                }
            }
            await RetireDraftAsync(oldDraft, token);
            return result;
        }
        catch (Exception error) when (error is MailboxQuotaExceededException or DomainQuotaExceededException)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Mailbox quota exceeded."));
        }
    }

    private async Task AddComposeAttachmentsAsync(long accountId, IEnumerable<ComposeAttachment> attachments,
        BodyBuilder body, CancellationToken token)
    {
        long bytes = 0;
        foreach (var part in attachments)
        {
            if (part.SourceMessageId == 0)
            {
                if (part.Filename.Length is 0 or > 255) throw WebmailMailbox.Invalid("Invalid attachment name.");
                bytes += part.Data.Length;
                if (bytes > ComposeFilesLimit) throw WebmailMailbox.Invalid("Attachments are too large.");
                var attachment = body.Attachments.Add(mimeInspection.SanitizeFileName(part.Filename), part.Data.ToByteArray());
                if (attachment.ContentDisposition is { } disposition) disposition.Size = part.Data.Length;
                continue;
            }

            var row = await mailbox.FindMessageAsync(accountId, part.SourceMessageId, token);
            if (row.Size > ComposeFilesLimit || !int.TryParse(part.SourceAttachmentId.AsSpan(part.SourceAttachmentId.LastIndexOf('.') + 1),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var index) || part.SourceAttachmentId != AttachmentId(row.Id, index))
                throw WebmailMailbox.Invalid("Invalid source attachment.");

            await using var source = await mailbox.OpenAsync(row, token);
            // Non-persistent parsing keeps attachment content available after the source stream closes.
            using var original = await MimeMessage.LoadAsync(source, persistent: false, cancellationToken: token);
            var entity = AttachmentParts(original.Body).ElementAtOrDefault(index) ?? throw WebmailMailbox.NotFound();
            await using var encoded = new MemoryStream();
            await entity.WriteToAsync(encoded, token);
            bytes += encoded.Length;
            if (bytes > ComposeFilesLimit) throw WebmailMailbox.Invalid("Attachments are too large.");
            encoded.Position = 0;
            body.Attachments.Add(await MimeEntity.LoadAsync(encoded, token));
        }
    }

    private async Task RetireDraftAsync(WebmailMailbox.MessageRow? draft, CancellationToken token)
    {
        if (draft is null) return;
        try
        {
            await mailboxes.StoreFlagsAsync(draft.FolderId, Uid(draft.Uid), true, "+FLAGS", [@"\Deleted"], token);
            await mailboxes.ExpungeUidAsync(draft.FolderId, draft.Uid, token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Webmail could not retire previous draft {DraftId}.", draft.Id);
        }
    }

    private static void AddAddresses(InternetAddressList list, string value)
    {
        if (value.Length == 0) return;
        if (value.Length > 8192 || !InternetAddressList.TryParse(value, out var parsed) ||
            parsed.Any(address => address is not MailboxAddress) || parsed.Mailboxes.Any(x => !x.Address.Contains('@')))
            throw WebmailMailbox.Invalid("Invalid recipient address.");
        list.AddRange(parsed);
    }

    private static string Uid(long value) => value.ToString(CultureInfo.InvariantCulture);
}
