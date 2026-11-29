using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MailServer.Domain;
using MailServer.Webmail.V1;
using MimeKit;
using MailboxLoginRequest = MailServer.Webmail.V1.LoginRequest;

namespace MailServer.Api;

internal sealed class WebmailGrpcService(
    IAccountAuthenticator authenticator,
    IMailboxService mailboxes,
    IMimeInspectionService mimeInspection,
    PartitionedRateLimiter<IPAddress?> loginLimiter,
    WebmailCredentials credentials,
    WebmailMailbox mailbox,
    WebmailSubmission submission,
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
        var authenticated = await authenticator.AuthenticateMailboxAsync(request.Address, request.Password, token);
        if (authenticated is not { } accountId)
        {
            logger.LogWarning("Webmail login failed via gateway {Remote}.", context.GetHttpContext().Connection.RemoteIpAddress);
            throw WebmailCredentials.Unauthorized();
        }
        var address = await mailbox.GetAddressAsync(accountId, token);
        var credential = credentials.Issue(accountId);
        return new LoginResponse
        {
            Credential = credential.Token,
            Session = CreateSession(address, credential.ExpiresAt)
        };
    }

    public override async Task<Session> GetSession(Empty request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        return CreateSession(user.Address, user.ExpiresAt);
    }

    public override async Task<ContactSearchResponse> SearchContacts(ContactSearchRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        return await mailbox.SearchContactsAsync(user.AccountId, SearchTerm(request.Query), request.Offset, context.CancellationToken);
    }

    public override async Task<SubmissionResult> SubmitMessage(IAsyncStreamReader<SubmissionFrame> requestStream, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        return await submission.SubmitAsync(user.AccountId, user.Address, requestStream,
            context.GetHttpContext(), context.CancellationToken);
    }

    public override async Task<ListFoldersResponse> ListFolders(Empty request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var response = new ListFoldersResponse();
        var folders = await mailboxes.ListAsync(user.AccountId, context.CancellationToken);
        response.Folders.AddRange(folders.Select(folder => new Folder
        {
            Id = folder.Id.ToString("D"),
            Name = folder.Name,
            TotalCount = folder.Exists,
            UnreadCount = folder.Unseen
        }));
        return response;
    }

    public override async Task<MessagePage> ListMessages(ListMessagesRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        return await mailbox.ReadPageAsync(user.AccountId, new WebmailQuery(ParseId(request.FolderId, "folder")),
            PageSize(request.PageSize), request.Cursor, context.CancellationToken);
    }

    public override async Task<MessagePage> SearchMessages(SearchMessagesRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var since = ReadDate(request.Since);
        var before = ReadDate(request.Before);
        if (since >= before) throw WebmailMailbox.Invalid("Invalid search date range.");
        var filter = new WebmailQuery(request.HasFolderId ? ParseId(request.FolderId, "folder") : null,
            SearchTerm(request.Keyword), SearchTerm(request.Subject), SearchTerm(request.From),
            SearchTerm(request.Recipient), since, before, request.HasUnread ? request.Unread : null);
        return await mailbox.ReadPageAsync(user.AccountId, filter, PageSize(request.PageSize), request.Cursor,
            context.CancellationToken);
    }

    public override async Task<MessageDetail> GetMessage(GetMessageRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var token = context.CancellationToken;
        var row = await mailbox.FindMessageAsync(user.AccountId, ParseId(request.MessageId, "message"), token);
        await using var content = await mailbox.OpenAsync(row, token);
        using var message = await ReadMimeAsync(content, token);
        var text = message.TextBody ?? "";
        var html = message.HtmlBody ?? "";
        var response = new MessageDetail
        {
            Summary = WebmailMailbox.Summarize(row, WebmailMailbox.MessageHeaders.Read(message.Headers, row.EnvelopeFrom)),
            TextBody = WebmailMailbox.Limit(text, BodyLimit),
            HtmlBody = WebmailMailbox.Limit(html, BodyLimit),
            BodyTruncated = text.Length > BodyLimit || html.Length > BodyLimit
        };
        response.Attachments.AddRange(Attachments(message.Body)
            .Select((entity, index) => DescribeAttachment(entity, AttachmentId(row.Id, index))));
        return response;
    }

    public override async Task DownloadAttachment(DownloadAttachmentRequest request,
        IServerStreamWriter<AttachmentChunk> responseStream, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var token = context.CancellationToken;
        var row = await mailbox.FindMessageAsync(user.AccountId, ParseId(request.MessageId, "message"), token);
        var id = request.AttachmentId;
        if (id.Length > 48 || !int.TryParse(id.AsSpan(id.LastIndexOf('.') + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var index) || id != AttachmentId(row.Id, index))
            throw WebmailMailbox.NotFound();

        await using var content = await mailbox.OpenAsync(row, token);
        using var message = await ReadMimeAsync(content, token);
        var entity = Attachments(message.Body).ElementAtOrDefault(index) ?? throw WebmailMailbox.NotFound();
        await responseStream.WriteAsync(new AttachmentChunk { Attachment = DescribeAttachment(entity, id) }, token);
        await using var destination = new GrpcAttachmentStream(responseStream);
        if (entity is MessagePart { Message: { } attachedMessage })
            await attachedMessage.WriteToAsync(destination, token);
        else if (entity is MimePart { Content: { } attachment })
            await attachment.DecodeToAsync(destination, token);
        await destination.FlushAsync(token);
    }

    private Attachment DescribeAttachment(MimeEntity entity, string id)
    {
        var fileName = entity.ContentDisposition?.FileName ?? entity.ContentType.Name;
        return new Attachment
        {
            Id = id,
            FileName = WebmailMailbox.Limit(mimeInspection.SanitizeFileName(
                fileName ?? (entity is MessagePart ? "message.eml" : "attachment")), 255),
            ContentType = WebmailMailbox.Limit(entity.ContentType.MimeType, 255)
        };
    }

    private static IEnumerable<MimeEntity> Attachments(MimeEntity? entity)
    {
        if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
                foreach (var attachment in Attachments(child))
                    yield return attachment;
        }
        else if (entity is MessagePart { Message: not null } ||
            entity is MimePart { Content: not null } part && (part.IsAttachment || !string.IsNullOrEmpty(part.FileName)))
        {
            yield return entity;
        }
    }

    private static async Task<MimeMessage> ReadMimeAsync(Stream content, CancellationToken token)
    {
        try { return await MimeMessage.LoadAsync(content, content.CanSeek ? MimeContentStorage.Source : MimeContentStorage.Memory, token); }
        catch (FormatException)
        {
            throw new RpcException(new Status(StatusCode.DataLoss, "The stored MIME message could not be read."));
        }
    }

    private async Task<(Guid AccountId, string Address, DateTimeOffset ExpiresAt)> RequireUserAsync(ServerCallContext context)
    {
        var user = credentials.Validate(context.RequestHeaders);
        var address = await mailbox.GetAddressAsync(user.AccountId, context.CancellationToken);
        return (user.AccountId, address, user.ExpiresAt);
    }

    private static Session CreateSession(string address, DateTimeOffset expiresAt) =>
        new() { Address = address, ExpiresAt = Timestamp.FromDateTimeOffset(expiresAt) };

    private static string AttachmentId(Guid messageId, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{messageId:N}.{index}");

    private static Guid ParseId(string value, string resource) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
            ? id : throw WebmailMailbox.Invalid($"A valid {resource} ID is required.");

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
