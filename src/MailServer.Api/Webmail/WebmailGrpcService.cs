using Google.Protobuf;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MailServer.Infrastructure;
using Microsoft.EntityFrameworkCore;
using MailServer.Domain;
using MailServer.Webmail.V1;
using MimeKit;
using MailboxLoginRequest = MailServer.Webmail.V1.LoginRequest;

namespace MailServer.Api;

internal sealed partial class WebmailGrpcService(
    IAccountAuthenticator authenticator,
    IMailboxService mailboxes,
    IMimeInspectionService mimeInspection,
    PartitionedRateLimiter<IPAddress?> loginLimiter,
    WebmailCredentials credentials,
    WebmailSessions sessions,
    ICredentialService verifier,
    IDbContextFactory<MailDbContext> factory,
    MessageActions actions,
    MeetingService meetings,
    MailboxFolderManagementService folderManagement,
    WebmailMailbox mailbox,
    IInboundMessageService inbound,
    ISmtpSenderAuthorizer senderAuthorizer,
    ILogger<WebmailGrpcService> logger) : Webmail.V1.Webmail.WebmailBase
{
    private const int BodyLimit = 1_048_576;

    public override async Task<LoginResponse> Login(MailboxLoginRequest request, ServerCallContext context)
    {
        using var lease = loginLimiter.AttemptAcquire(context.GetHttpContext().Connection.RemoteIpAddress);
        if (!lease.IsAcquired) throw new RpcException(new Status(StatusCode.ResourceExhausted, "Too many login requests."));
        if (string.IsNullOrWhiteSpace(request.Address) || request.Address.Length > 320 ||
            request.Password.Length is 0 or > 1024)
            throw WebmailMailbox.Invalid("A mailbox address and password are required.");

        var token = context.CancellationToken;
        var accountId = await authenticator.AuthenticateMailboxAsync(request.Address, request.Password, token)
            ?? throw WebmailCredentials.Unauthorized();
        await using var db = await factory.CreateDbContextAsync(token);
        var account = await db.Accounts.Where(x => x.Id == accountId && x.IsEnabled && x.Domain.IsActive)
            .Select(x => new { Address = x.LocalPart + "@" + x.Domain.Name, x.PasswordHash }).SingleOrDefaultAsync(token);
        if (account is null || !verifier.VerifyPassword(account.PasswordHash, request.Password, out _))
            throw WebmailCredentials.Unauthorized();
        var result = await sessions.StartAsync(accountId, account.PasswordHash, account.Address, request, token);
        result.Session = await CreateSessionAsync(accountId, account.Address, result.Session.ExpiresAt.ToDateTimeOffset(), token);
        return result;
    }

    public override Task<LoginResponse> RenewSession(RenewRequest request, ServerCallContext context) =>
        sessions.RenewAsync(request, context.CancellationToken);

    public override Task<DeviceList> Devices(DeviceRequest request, ServerCallContext context) =>
        sessions.DevicesAsync(credentials.Validate(context.RequestHeaders).Key, request.Revoke, context.CancellationToken);

    public override async Task<Session> GetSession(Empty request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        return await CreateSessionAsync(user.AccountId, user.Address, user.ExpiresAt, context.CancellationToken);
    }

    public override async Task<ListFoldersResponse> ListFolders(Empty request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var response = new ListFoldersResponse();
        var folders = await mailboxes.ListAsync(user.AccountId, context.CancellationToken);
        response.Folders.AddRange(folders.Select(folder => new Folder
        {
            Id = folder.Id,
            Name = folder.Name,
            TotalCount = folder.Exists,
            CanDelete = !MailboxNames.IsSystemFolder(folder.Name),
            UnreadCount = folder.Unseen
        }));
        response.Folders.AddRange(await mailbox.ListSharedFoldersAsync(user.AccountId, context.CancellationToken));
        return response;
    }

    public override async Task<MessagePage> ListMessages(ListMessagesRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        if (request.FolderId <= 0) throw WebmailMailbox.Invalid("A valid folder ID is required.");
        return await mailbox.ReadPageAsync(user.AccountId, new WebmailQuery(request.FolderId),
            PageSize(request.PageSize), request.Cursor, context.CancellationToken);
    }

    public override async Task<MessagePage> SearchMessages(SearchMessagesRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        if (request.HasFolderId && request.FolderId <= 0)
            throw WebmailMailbox.Invalid("A valid folder ID is required.");
        var since = ReadDate(request.Since);
        var before = ReadDate(request.Before);
        if (since >= before) throw WebmailMailbox.Invalid("Invalid search date range.");
        var filter = new WebmailQuery(request.HasFolderId ? request.FolderId : null,
            SearchTerm(request.Keyword), SearchTerm(request.Subject), SearchTerm(request.From),
            SearchTerm(request.Recipient), since, before, request.HasUnread ? request.Unread : null, request.Starred);
        return await mailbox.ReadPageAsync(user.AccountId, filter, PageSize(request.PageSize), request.Cursor,
            context.CancellationToken);
    }

    private static async Task<string> ResolveInlineImagesAsync(MimeMessage message, CancellationToken token)
    {
        var html = message.HtmlBody ?? "";
        // Only resolve embedded raster content. External URLs are never fetched.
        if (html.Contains("cid:", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var part in message.BodyParts.OfType<MimePart>().Take(128))
            {
                if (part.ContentId is not { Length: > 0 } cid || part.Content == null ||
                    part.ContentType.MimeType is not ("image/png" or "image/jpeg" or "image/webp") ||
                    part.Content.Stream is not { Length: <= 2 * BodyLimit }) continue;
                var link = "cid:" + cid;
                var at = html.IndexOf(link, StringComparison.Ordinal);
                if (at < 0) continue;
                using var image = new MemoryStream();
                await part.Content.DecodeToAsync(image, token);
                var data = "data:" + part.ContentType.MimeType + ";base64," + Convert.ToBase64String(image.ToArray());
                if (html.Length + data.Length <= BodyLimit) html = html.Remove(at, link.Length).Insert(at, data);
            }
        }
        return html;
    }

    public override async Task<MessageDetail> GetMessage(GetMessageRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var token = context.CancellationToken;
        var row = await mailbox.FindMessageAsync(user.AccountId, request.MessageId, token);
        var detailKey = "detail1:" + System.Text.Json.JsonSerializer.Serialize(new
            { row.ContentKey, row.Id, row.EnvelopeFrom, row.FolderName, user.AccountId, user.Address });
        using var loading = await mailbox.Loads.AcquireAsync(detailKey, token);
        if (mailbox.Disk is { } cache && await cache.ReadFileAsync(detailKey, token) is { } bytes)
        {
            try
            {
                var cached = MessageDetail.Parser.ParseFrom(bytes);
                var summary = cached.Summary;
                if (summary != null)
                {
                    cached.Summary = WebmailMailbox.Summarize(row, new(summary.Subject, summary.From, summary.To, summary.Cc));
                    cached.Starred = cached.Summary.Starred;
                    return cached;
                }
            }
            catch (InvalidProtocolBufferException) { }
        }
        await using var content = await mailbox.OpenAsync(row, token);
        using var message = await ReadMimeAsync(content, token);
        var text = message.TextBody ?? "";
        var html = await ResolveInlineImagesAsync(message, token);
        var response = new MessageDetail
        {
            Summary = WebmailMailbox.Summarize(row, WebmailMailbox.MessageHeaders.Read(message.Headers, row.EnvelopeFrom)),
            TextBody = WebmailMailbox.Limit(text, BodyLimit),
            HtmlBody = WebmailMailbox.Limit(html, BodyLimit),
            BodyTruncated = text.Length > BodyLimit || html.Length > BodyLimit,
            Bcc = row.FolderName.Equals("Drafts", StringComparison.OrdinalIgnoreCase)
                ? WebmailMailbox.Limit(string.Join(", ", message.Bcc.Mailboxes.Select(address => address.Address)), 2048)
                : ""
        };
        var target = message.ReplyTo.Mailboxes.FirstOrDefault() ?? message.From.Mailboxes.FirstOrDefault();
        if (target?.Address == user.Address)
            target = message.To.Mailboxes.FirstOrDefault(x => x.Address != user.Address) ?? target;
        response.ReplyAddress = target?.Address ?? "";
        response.ReplyCc.AddRange(message.To.Mailboxes.Concat(message.Cc.Mailboxes)
            .Select(x => x.Address).Where(x => x != response.ReplyAddress && x != user.Address).Distinct(StringComparer.Ordinal));
        response.Starred = row.Flags.Split(' ').Contains("\\Flagged", StringComparer.OrdinalIgnoreCase);
        response.Draft = row.FolderName.Equals("Drafts", StringComparison.OrdinalIgnoreCase);
        if (response.Draft)
        {
            response.DraftBcc = message.Bcc.ToString();
            response.DraftBody = response.TextBody;
            response.DraftSource = message.Headers["X-Webmail-Source"] ?? "";
            response.DraftMode = message.Headers["X-Webmail-Mode"] ?? "new";
            response.DraftQuote = message.Headers["X-Webmail-Quote"] == "yes";
            response.DraftPlain = message.Headers["X-Webmail-Plain"] == "yes";
            response.DraftUrgent = message.Headers["Importance"]?.Equals("high", StringComparison.OrdinalIgnoreCase) == true;
            response.DraftSendAt = message.Headers["X-Webmail-Send-At"] ?? "";
            response.DraftReceipt = message.Headers["X-Webmail-Receipt"] == "yes";
        }
        var (invitation, cards) = MeetingContent.Read(message);
        if (invitation != null) response.Invitation = ToInfo(invitation);
        foreach (var card in cards)
        {
            var contact = new ContactCard { Name = card.Name };
            contact.Emails.AddRange(card.Emails);
            contact.Phones.AddRange(card.Phones);
            response.Contacts.Add(contact);
        }
        response.ReceiptRequested = message.Headers.Contains("Disposition-Notification-To");
        response.HasUnsubscribe = MessageActions.UnsubscribeUri(message) != null;
        var parts = AttachmentParts(message.Body);
        var directory = new List<PartInfo>();
        for (var index = 0; index < parts.Length; index++)
        {
            var entity = parts[index];
            var attachment = DescribeAttachment(entity, AttachmentId(row.Id, index));
            if (IsFileAttachment(entity))
            {
                if (!attachment.HasSize) attachment.Size = await AttachmentSizeAsync(entity, token);
                response.Attachments.Add(attachment);
            }
            else
            {
                response.InlineImages.Add(attachment);
            }
            if (parts.Length <= 128)
                directory.Add(Locate(entity, attachment, content));
        }
        if (directory.Count > 0) mailbox.Disk?.Put($"parts2:{row.ContentKey}:{row.Id}", directory);
        if (mailbox.Disk is { } store && response.CalculateSize() <= MailDiskCache.FileLimit)
            await store.SaveFileAsync(detailKey, response.ToByteArray(), token);
        return response;
    }

    public override async Task<MailPreferenceSettings> GetMailPreferences(Empty request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        await using var db = await factory.CreateDbContextAsync(context.CancellationToken);
        var preferences = await MailPreferences.ReadAsync(db, user.AccountId, context.CancellationToken);
        return new MailPreferenceSettings
        {
            VacationDisabled = preferences.Disabled, VacationAlways = preferences.Always,
            Revision = preferences.Revision,
            HasLegacyBackup = preferences.LegacyBackup != null,
            Rules = { preferences.Rules.Select(r => new InboxRule
            {
                Name = r.Name, Field = r.Field, Op = r.Op, Values = { r.Values }, Folder = r.Folder, Enabled = r.Enabled
            }) },
            VacationText = preferences.AwayText, IntervalDays = preferences.Days,
            StartsAt = preferences.Starts is { } start ? Timestamp.FromDateTimeOffset(start) : null,
            EndsAt = preferences.Ends is { } end ? Timestamp.FromDateTimeOffset(end) : null
        };
    }

    public override async Task<Empty> SaveMailPreferences(MailPreferenceSettings request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        await using var db = await factory.CreateDbContextAsync(context.CancellationToken);
        try
        {
            await new MailPreferences(request.Rules.Select(r => new IncomingRule(r.Name, r.Field, r.Op,
                r.Values.ToArray(), r.Folder, r.Enabled)).ToArray(), request.VacationText, ReadDate(request.StartsAt), ReadDate(request.EndsAt),
                request.IntervalDays == 0 ? 7 : request.IntervalDays, request.VacationDisabled, request.VacationAlways).SaveAsync(db, user.AccountId, context.CancellationToken, request.Revision);
            return new Empty();
        }
        catch (DbUpdateConcurrencyException) { throw new RpcException(new Status(StatusCode.Aborted, "Mail settings changed. Refresh and retry.")); }
        catch (FormatException) { throw WebmailMailbox.Invalid("Invalid rule or vacation settings."); }
    }

    public override Task<ActionResult> SendReadReceipt(MessageConsent request, ServerCallContext context) =>
        ApplyActionAsync(request, context, true);

    public override Task<ActionResult> Unsubscribe(MessageConsent request, ServerCallContext context) =>
        ApplyActionAsync(request, context, false);

    private async Task<ActionResult> ApplyActionAsync(MessageConsent request, ServerCallContext context, bool receipt)
    {
        var user = await RequireUserAsync(context);
        var token = context.CancellationToken;
        var row = await mailbox.FindMessageAsync(user.AccountId, request.MessageId, token);
        await using var content = await mailbox.OpenAsync(row, token);
        using var message = await ReadMimeAsync(content, token);
        try
        {
            return new ActionResult { Sent = receipt
                ? await actions.ReceiptAsync(user.AccountId, user.Address, row.EnvelopeFrom, message, request.Confirm, token)
                : await actions.UnsubscribeAsync(user.AccountId, message, request.Confirm, token) };
        }
        catch (HttpRequestException)
        { throw new RpcException(new Status(StatusCode.Unavailable, "Subscription endpoint unavailable.")); }
    }

    internal static MeetingInfo ToInfo(MeetingData data)
    {
        var result = new MeetingInfo
        {
            Key = new MeetingKey { Uid = data.Uid, Organizer = data.Organizer }, Sequence = data.Sequence,
            Method = data.Method, Title = data.Title, Description = data.Description, Location = data.Location,
            Start = data.Start, End = data.End, TimeZone = data.Zone, AllDay = data.AllDay,
            RecurrenceId = data.Instance, RecurrenceRule = data.Rule, Cancelled = data.Cancelled
        };
        foreach (var pair in data.Guests)
            result.Attendees.Add(new MeetingGuest { Address = pair.Key, Status = pair.Value });
        return result;
    }

    private async Task<MeetingInfo> RunMeetingAsync(ServerCallContext context, Func<long, CancellationToken, Task<MeetingState>> action)
    {
        var user = await RequireUserAsync(context);
        try
        {
            var state = await action(user.AccountId, context.CancellationToken);
            var info = ToInfo(state.Event);
            info.CancelledInstances.AddRange(state.Exclusions);
            if (user.Address == state.Event.Organizer)
            {
                var hosted = await meetings.HostedDomainsAsync(state, context.CancellationToken);
                foreach (var item in info.Attendees)
                {
                    item.Affiliation = hosted.Contains(item.Address.Split('@')[^1]) ? "internal" : "external";
                    item.RepliedAt = state.ReplyTimes.GetValueOrDefault("|" + item.Address, "");
                }
                info.RemindedAt = state.RemindedAt?.ToString("O") ?? "";
                foreach (var change in state.History.AsEnumerable().Reverse())
                    info.History.Add(new MeetingGuest { Address = change.Address, Status = change.Status,
                        RepliedAt = change.Stamp, RecurrenceId = change.Instance, Sequence = change.Sequence });
            }
            foreach (var (instance, replies) in state.InstanceReplies)
                foreach (var (address, status) in replies)
                    info.InstanceReplies.Add(new MeetingGuest { Address = address, Status = status, RecurrenceId = instance });
            return info;
        }
        catch (Exception e) when (e is ArgumentException or FormatException)
        { throw WebmailMailbox.Invalid("Invalid meeting fields."); }
        catch (Exception e) when (e is KeyNotFoundException or UnauthorizedAccessException)
        { throw new RpcException(new Status(StatusCode.NotFound, "Meeting not found.")); }
        catch (Exception e) when (e is DbUpdateConcurrencyException or InvalidOperationException)
        { throw new RpcException(new Status(StatusCode.Aborted, "Reload the meeting before retrying.")); }
    }

    public override Task<MeetingInfo> GetMeeting(MeetingKey request, ServerCallContext context) =>
        RunMeetingAsync(context, (id, ct) => meetings.GetAsync(id, request.Organizer, request.Uid, ct));

    public override Task<MeetingInfo> SaveMeeting(SaveMeetingRequest request, ServerCallContext context) =>
        RunMeetingAsync(context, (id, ct) => meetings.SaveAsync(id, request.RequestId, request.Uid, request.ExpectedSequence,
            request.Title, request.Location, request.Description, request.Start, request.End, request.Attendees, request.RecurrenceRule, ct));

    public override Task<MeetingInfo> ReplyMeeting(ReplyMeetingRequest request, ServerCallContext context) =>
        RunMeetingAsync(context, (id, ct) => meetings.ReplyAsync(id, request.Key?.Organizer ?? "", request.Key?.Uid ?? "",
            request.Sequence, request.Status, request.RecurrenceId, ct));

    public override Task<MeetingInfo> RemindMeeting(RemindMeetingRequest request, ServerCallContext context) =>
        RunMeetingAsync(context, (id, ct) => meetings.RemindAsync(id, request.Uid, request.ExpectedSequence, ct));

    public override Task<MeetingInfo> CancelMeeting(CancelMeetingRequest request, ServerCallContext context) =>
        RunMeetingAsync(context, (id, ct) => meetings.CancelAsync(id, request.Uid, request.ExpectedSequence, request.RecurrenceId, ct));

    public override async Task GetRawMessage(GetMessageRequest request,
        IServerStreamWriter<AttachmentChunk> responseStream, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var token = context.CancellationToken;
        var row = await mailbox.FindMessageAsync(user.AccountId, request.MessageId, token);
        await using var content = await mailbox.OpenAsync(row, token);
        await using var destination = new GrpcAttachmentStream(responseStream);
        await content.CopyToAsync(destination, token);
        await destination.FlushAsync(token);
    }

    public override async Task DownloadAttachment(DownloadAttachmentRequest request,
        IServerStreamWriter<AttachmentChunk> responseStream, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var token = context.CancellationToken;
        var row = await mailbox.FindMessageAsync(user.AccountId, request.MessageId, token);
        var id = request.AttachmentId;
        if (id.Length > 32 || !int.TryParse(id.AsSpan(id.LastIndexOf('.') + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var index) || id != AttachmentId(row.Id, index))
            throw WebmailMailbox.NotFound();

        var key = $"part2:{row.ContentKey}:{id}";
        var disk = mailbox.Disk;
        var catalog = $"parts2:{row.ContentKey}:{row.Id}";
        var info = disk?.Read<PartInfo[]>([catalog]).GetValueOrDefault(catalog)?.ElementAtOrDefault(index)
            ?? disk?.Read<PartInfo>([key]).GetValueOrDefault(key);
        if (info?.Description(id) is { } metadata && disk != null)
        {
            if (await disk.ReadFileAsync(key, token) is { } data)
            {
                await responseStream.WriteAsync(new AttachmentChunk { Attachment = metadata }, token);
                await using var output = new GrpcAttachmentStream(responseStream);
                await output.WriteAsync(data, token);
                await output.FlushAsync(token);
                return;
            }
            if (info.Start >= 0 && info.End >= info.Start && info.End <= row.Size && System.Enum.IsDefined(info.Encoding))
            {
                await using var raw = await mailbox.OpenAsync(row, token);
                if (raw.CanSeek && raw.Length == row.Size)
                {
                    await responseStream.WriteAsync(new AttachmentChunk { Attachment = metadata }, token);
                    await using var output = new GrpcAttachmentStream(responseStream);
                    using var part = new MimeContent(new MimeKit.IO.BoundStream(raw, info.Start, info.End, true), info.Encoding);
                    await part.DecodeToAsync(output, token);
                    await output.FlushAsync(token);
                    return;
                }
            }
        }
        await using var content = await mailbox.OpenAsync(row, token);
        using var message = await ReadMimeAsync(content, token);
        var entity = AttachmentParts(message.Body).ElementAtOrDefault(index) ?? throw WebmailMailbox.NotFound();
        var description = DescribeAttachment(entity, id);
        await responseStream.WriteAsync(new AttachmentChunk { Attachment = description }, token);
        await using var destination = new GrpcAttachmentStream(responseStream);
        disk?.Put(key, Locate(entity, description, content));
        if (disk != null && entity is MimePart { Content.Stream: { CanSeek: true, Length: <= 131072 } })
        {
            using var buffer = new MemoryStream();
            await WriteAttachmentAsync(entity, buffer, token);
            var payload = buffer.ToArray();
            await destination.WriteAsync(payload, token);
            await disk.SaveFileAsync(key, payload, token);
        }
        else await WriteAttachmentAsync(entity, destination, token);
        await destination.FlushAsync(token);
    }

    internal sealed record PartInfo(byte[] Metadata, long Start, long End, ContentEncoding Encoding)
    {
        public Attachment? Description(string id)
        {
            if (Metadata == null) return null;
            try
            {
                var description = Attachment.Parser.ParseFrom(Metadata);
                return description.Id == id ? description : null;
            }
            catch (InvalidProtocolBufferException) { return null; }
        }
    }

    internal static PartInfo Locate(MimeEntity entity, Attachment description, Stream raw) =>
        entity is MimePart { Content: { Stream: MimeKit.IO.BoundStream range } body } &&
        ReferenceEquals(range.BaseStream, raw) && raw.CanSeek && range.StartBoundary >= 0 &&
        range.EndBoundary <= raw.Length && range.EndBoundary - range.StartBoundary == range.Length
            ? new(description.ToByteArray(), range.StartBoundary, range.EndBoundary, body.Encoding)
            : new(description.ToByteArray(), -1, -1, ContentEncoding.Default);

    private Attachment DescribeAttachment(MimeEntity entity, string id)
    {
        var fileName = entity.ContentDisposition?.FileName ?? entity.ContentType.Name;
        var attachment = new Attachment
        {
            Id = id,
            FileName = WebmailMailbox.Limit(mimeInspection.SanitizeFileName(
                fileName ?? (entity is MessagePart ? "message.eml" : entity.ContentType.MimeType.ToLowerInvariant() switch
                {
                    "text/calendar" => "meeting.ics",
                    "text/vcard" or "text/x-vcard" => "contact.vcf",
                    _ => "attachment"
                })), 255),
            ContentType = WebmailMailbox.Limit(entity.ContentType.MimeType, 255),
            ContentId = WebmailMailbox.Limit(entity.ContentId ?? "", 1024)
        };
        if (entity.ContentDisposition?.Size is { } size && size >= 0) attachment.Size = size;
        return attachment;
    }

    private static MimeEntity[] AttachmentParts(MimeEntity? body)
    {
        var parts = AttachmentLeaves(body).ToArray();
        // Preserve the indices of attachments already exposed in download URLs.
        return parts.Where(IsFileAttachment).Concat(parts.Where(part => !IsFileAttachment(part))).ToArray();
    }

    private static bool IsFileAttachment(MimeEntity entity) =>
        entity is MessagePart { Message: not null } ||
        entity is MimePart { Content: not null } part && (part.IsAttachment || !string.IsNullOrEmpty(part.FileName) ||
            part.ContentType.MimeType.ToLowerInvariant() is "text/calendar" or "text/vcard" or "text/x-vcard");

    private static IEnumerable<MimeEntity> AttachmentLeaves(MimeEntity? entity)
    {
        if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
                foreach (var attachment in AttachmentLeaves(child))
                    yield return attachment;
        }
        else if (entity is not null && (IsFileAttachment(entity) ||
            entity is MimePart { Content: not null } part && part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(part.ContentId)))
        {
            yield return entity;
        }
    }

    private static async Task WriteAttachmentAsync(MimeEntity entity, Stream destination, CancellationToken token)
    {
        if (entity is MessagePart { Message: { } attachedMessage })
            await attachedMessage.WriteToAsync(destination, token);
        else if (entity is MimePart { Content: { } attachment })
            await attachment.DecodeToAsync(destination, token);
    }

    private static async Task<long> AttachmentSizeAsync(MimeEntity entity, CancellationToken token)
    {
        if (entity is MimePart { Content: { Stream: { CanSeek: true } source } content } &&
            content.Encoding is ContentEncoding.Default or ContentEncoding.SevenBit or ContentEncoding.EightBit or ContentEncoding.Binary)
            return source.Length;

        using var counter = new AttachmentSizeStream();
        await WriteAttachmentAsync(entity, counter, token);
        return counter.Length;
    }

    private sealed class AttachmentSizeStream : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _length += count;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _length += buffer.Length;
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<MimeMessage> ReadMimeAsync(Stream content, CancellationToken token)
    {
        try { return await MimeMessage.LoadAsync(content, persistent: content.CanSeek, cancellationToken: token); }
        catch (FormatException)
        {
            throw new RpcException(new Status(StatusCode.DataLoss, "The stored MIME message could not be read."));
        }
    }

    private async Task<(long AccountId, string Address, DateTimeOffset ExpiresAt)> RequireUserAsync(ServerCallContext context)
    {
        var user = credentials.Validate(context.RequestHeaders);
        var found = await sessions.ResolveAsync(user.Key, false, context.CancellationToken);
        return (found.Row.AccountId, found.Address, user.ExpiresAt);
    }

    private async Task<Session> CreateSessionAsync(long id, string address, DateTimeOffset expiresAt, CancellationToken token)
    {
        var session = new Session { Address = address, ExpiresAt = Timestamp.FromDateTimeOffset(expiresAt) };
        session.SharedAddresses.AddRange(await mailbox.SharedAddressesAsync(id, token));
        return session;
    }

    private static string AttachmentId(long messageId, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{messageId}.{index}");

    private static int PageSize(int size) => size switch
    {
        0 => 25,
        > 0 and <= 50 => size,
        _ => throw WebmailMailbox.Invalid("Page size must be between 1 and 50.")
    };

    private static DateTimeOffset? ReadDate(Timestamp? value)
    {
        try { return value?.ToDateTimeOffset(); }
        catch (InvalidOperationException) { throw WebmailMailbox.Invalid("Invalid search date."); }
    }

    private static string SearchTerm(string value)
    {
        if (value.Length > 200) throw WebmailMailbox.Invalid("Search terms are limited to 200 characters.");
        return value.Trim().Normalize(NormalizationForm.FormKC);
    }
}
