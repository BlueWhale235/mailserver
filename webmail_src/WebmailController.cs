using Google.Protobuf.WellKnownTypes;
using Google.Protobuf;
using Grpc.Core;
using MailServer.Webmail.V1;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;
using MailboxRpc = MailServer.Webmail.V1.Webmail.WebmailClient;
using RpcCode = Grpc.Core.StatusCode;

namespace Webmail.Gateway;

public sealed partial class WebmailController(
    MailboxRpc client, BrowserSessions sessions, IAntiforgery antiforgery, ILogger<WebmailController> logger) : ControllerBase
{
    internal const string InboxPageRoute = "WebmailInboxPage";
    internal const string ReadPageRoute = "WebmailReadPage";

    [HttpGet("/api/webmail/session")]
    public IActionResult GetSession()
    {
        var current = sessions.Read(HttpContext);
        var authenticated = current is not null;
        var expired = !authenticated && Request.Cookies.ContainsKey(BrowserSessions.CookieName);
        if (expired) sessions.End(HttpContext);
        return Ok(new { authenticated, expired, address = current?.Address, accountId = current?.AccountId.ToString(), csrfToken = CsrfToken() });
    }

    [HttpPost("/api/webmail/session")]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> SignIn([FromBody] SignInInput? input, CancellationToken token)
    {
        if (!await antiforgery.IsRequestValidAsync(HttpContext))
            return Failure(StatusCodes.Status400BadRequest, "页面验证已过期，请重试。");
        var address = input?.Address?.Trim() ?? "";
        var password = input?.Password;
        var separator = address.LastIndexOf('@');
        if (address.Length > 320 || separator <= 0 || separator == address.Length - 1 ||
            address.Any(char.IsControl) || password is null || password.Length is 0 or > 1024)
            return Failure(StatusCodes.Status400BadRequest, "请输入完整邮箱地址和密码。");
        try
        {
            using var call = client.LoginAsync(new LoginRequest { Address = address, Password = password,
                Remember = input!.Remember, DeviceName = BrowserSessions.DeviceName(Request),
                DeviceId = BrowserSessions.DeviceId(HttpContext) },
                deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
            var result = await call.ResponseAsync;
            sessions.Start(HttpContext, result, input.Remember);
            return NoContent();
        }
        catch (RpcException error) when (error.StatusCode == RpcCode.Unauthenticated)
        {
            return Failure(StatusCodes.Status401Unauthorized, "邮箱地址或密码有误。");
        }
        catch (RpcException error)
        {
            return RpcFailure(error);
        }
    }

    [HttpDelete("/api/webmail/session")]
    public async Task<IActionResult> SignOutMailbox()
    {
        if (!await antiforgery.IsRequestValidAsync(HttpContext))
            return Failure(StatusCodes.Status400BadRequest, "页面验证已过期，请重试。");
        if (sessions.Read(HttpContext) is { } current)
        {
            try { await client.DevicesAsync(new DeviceRequest { Revoke = "current" }, current.Call(HttpContext.RequestAborted)); }
            catch (RpcException error) when (error.StatusCode == RpcCode.Unauthenticated) { }
            catch (RpcException error) { return RpcFailure(error); }
        }
        sessions.End(HttpContext);
        return NoContent();
    }

    [HttpPost("/api/webmail/session/activity")]
    public async Task<IActionResult> Activity(CancellationToken token)
    {
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return BadRequest();
        try { return await sessions.TouchAsync(HttpContext, client, token) ? NoContent() : RequireLogin(); }
        catch (RpcException e) { return RpcFailure(e); }
    }

    [HttpGet("/api/webmail/session/devices")]
    [HttpDelete("/api/webmail/session/devices/{id}")]
    public async Task<IActionResult> Devices([FromRoute] string? id, CancellationToken token)
    {
        if (id != null && !await antiforgery.IsRequestValidAsync(HttpContext)) return BadRequest();
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        try
        {
            var devices = await client.DevicesAsync(new DeviceRequest { Revoke = id ?? "" }, session.Call(token));
            return Ok(devices.Items.Select(x => new { x.Id, x.DeviceName, x.Current,
                createdAt = x.CreatedAt.ToDateTimeOffset(), lastActiveAt = x.LastActiveAt.ToDateTimeOffset() }));
        }
        catch (RpcException e) { return RpcFailure(e); }
    }

    [HttpGet("/api/webmail/mail")]
    public async Task<IActionResult> Inbox([FromQuery] MailQuery query, CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (!ValidQuery(query))
            return Failure(400, "文件夹或分页参数无效。");
        try
        {
            var navigation = await LoadNavigationAsync(session, query.Folder, token);
            return await LoadMailboxAsync(session, navigation, query, null, token);
        }
        catch (RpcException error)
        {
            return RpcFailure(error);
        }
    }

    [HttpGet("/api/webmail/mail/{id:long}")]
    public async Task<IActionResult> Read(long id, [FromQuery] MailQuery query, [FromQuery] string? back,
        CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (id <= 0) return Failure(400, "邮件标识无效。");
        if (!ValidQuery(query)) return Failure(400, "文件夹或分页参数无效。");
        try
        {
            using var call = client.GetMessageAsync(new GetMessageRequest { MessageId = id }, session.Call(token));
            var navigationTask = LoadNavigationAsync(session, null, token);
            await Task.WhenAll(call.ResponseAsync, navigationTask);
            var message = await call.ResponseAsync;
            var navigation = await navigationTask;
            query.Folder ??= message.Summary.FolderId;
            var returnUrl = back is not null && (back == "/mail" || back.StartsWith("/mail?", StringComparison.Ordinal)) &&
                Url.IsLocalUrl(back) ? back : InboxUrl(query, query.Cursor);
            var reader = new ReaderPage(message, returnUrl);
            return await LoadMailboxAsync(session, navigation, query, reader, token);
        }
        catch (RpcException error)
        {
            return RpcFailure(error);
        }
    }

    [HttpGet("/api/webmail/mail/{id:long}/detail")]
    public async Task<IActionResult> ReadDetail(long id, CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (id <= 0) return Failure(400, "邮件标识无效。");
        try
        {
            using var call = client.GetMessageAsync(new GetMessageRequest { MessageId = id }, session.Call(token));
            return Ok(ReaderResponse(await call.ResponseAsync));
        }
        catch (RpcException error)
        {
            return RpcFailure(error);
        }
    }

    [HttpGet("/api/webmail/mail/{id:long}/raw")]
    public async Task<IActionResult> ReadRaw(long id, CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (id <= 0) return Failure(400, "邮件标识无效。");
        try
        {
            using var call = client.GetRawMessage(new GetMessageRequest { MessageId = id },
                session.Call(token, timeoutSeconds: 600));
            Response.ContentType = "text/plain; charset=utf-8";
            await WriteMailBytesAsync(call.ResponseStream, token);
            return new EmptyResult();
        }
        catch (RpcException error)
        {
            if (Response.HasStarted)
            {
                logger.LogWarning("Raw message stream interrupted with gRPC status {Status}.", error.StatusCode);
                HttpContext.Abort();
                return new EmptyResult();
            }
            Response.ContentType = null;
            return RpcFailure(error);
        }
    }

    [HttpGet("/api/webmail/mail/starred")]
    public IActionResult Starred() =>
        sessions.Read(HttpContext) is null ? RequireLogin() : Ok(Array.Empty<object>());

    [HttpPost("/api/webmail/mail/actions")]
    public async Task<IActionResult> UpdateMessages([FromBody] WebmailAction? input, CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return Failure(400, "页面验证已过期，请重试。");
        if (input?.Ids is not { Length: > 0 and <= 100 } || input.Ids.Any(id => !long.TryParse(id, out var value) || value <= 0))
            return Failure(400, "无效的邮件标识。");
        var request = new UpdateMessagesRequest { Action = input.Action ?? "", FlagColor = input.FlagColor ?? "" };
        request.MessageIds.AddRange(input.Ids.Select(id => long.Parse(id, System.Globalization.CultureInfo.InvariantCulture)));
        try
        {
            await client.UpdateMessagesAsync(request, session.Call(token));
            return NoContent();
        }
        catch (RpcException error) { return RpcFailure(error); }
    }

    [HttpPost("/api/webmail/mail/compose")]
    [RequestSizeLimit(15 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 12 * 1024 * 1024, ValueLengthLimit = 2 * 1024 * 1024)]
    public async Task<IActionResult> Submit(CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (!Request.Headers.ContainsKey("X-Webmail-CSRF") || !await antiforgery.IsRequestValidAsync(HttpContext))
            return Failure(400, "页面验证已过期，请重试。");
        if (!Request.HasFormContentType) return Failure(400, "邮件格式无效。");
        IFormCollection form;
        try { form = await Request.ReadFormAsync(token); }
        catch (InvalidDataException) { return Failure(400, "邮件格式无效或超过大小限制。"); }
        var sources = form["sourceAttachments"];
        if (form.Files.Count + sources.Count > 50 ||
            form.Files.Sum(file => file.Length) > 12 * 1024 * 1024)
            return Failure(400, "附件最多 50 个，总大小不能超过 12 MB。");
        var draftId = form["draftId"].ToString();
        if (draftId.Length > 0 && (!long.TryParse(draftId, out var parsedId) || parsedId <= 0))
            return Failure(400, "草稿标识无效。");
        Timestamp? schedule = null;
        if (!string.IsNullOrEmpty(form["sendAt"]))
        {
            if (!DateTimeOffset.TryParse(form["sendAt"], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var due))
                return Failure(400, "定时发送时间无效。");
            if (form["draft"] != "true" && due <= DateTimeOffset.UtcNow)
                return Failure(400, "请选择未来的发送时间。");
            schedule = Timestamp.FromDateTimeOffset(due);
        }
        var request = new SubmitMessageRequest
        {
            Source = long.TryParse(form["source"], out var sourceId) ? sourceId : 0,
            Mode = form["mode"].ToString(),
            Quote = form["quote"].ToString() == "true",
            PlainQuote = form["plainQuote"].ToString() == "true",
            SendAt = schedule, Urgent = form["urgent"].ToString() == "true",
            Receipt = form["receipt"].ToString() == "true",
            FromAddress = form["from"].ToString(),
            To = form["to"].ToString(), Cc = form["cc"].ToString(), Bcc = form["bcc"].ToString(),
            Subject = form["subject"].ToString(), TextBody = form["textBody"].ToString(), HtmlBody = form["htmlBody"].ToString(),
            Draft = form["draft"].ToString() == "true", Separate = form["separate"].ToString() == "true",
            DraftId = draftId.Length == 0 ? 0 : long.Parse(draftId, System.Globalization.CultureInfo.InvariantCulture)
        };
        foreach (var file in form.Files)
        {
            await using var stream = file.OpenReadStream();
            request.Attachments.Add(new ComposeAttachment
            {
                Filename = Path.GetFileName(file.FileName),
                Data = await ByteString.FromStreamAsync(stream, token)
            });
        }
        foreach (var source in sources)
        {
            if (string.IsNullOrEmpty(source)) return Failure(400, "原邮件附件标识无效。");
            var separator = source.IndexOf('.');
            if (separator < 0 || !long.TryParse(source.AsSpan(0, separator), out var id) || id <= 0)
                return Failure(400, "原邮件附件标识无效。");
            request.Attachments.Add(new ComposeAttachment { SourceMessageId = id, SourceAttachmentId = source });
        }
        if (request.CalculateSize() > 15 * 1024 * 1024) return Failure(400, "邮件超过 Webmail 的大小限制。");
        try
        {
            var result = await client.SubmitMessageAsync(request, session.Call(token, timeoutSeconds: 120));
            return Ok(new { result.SentCount, result.PartiallySent, draftId = result.DraftId.ToString(),
                attachments = result.Attachments.Select(x => new { x.Id, name = x.FileName }) });
        }
        catch (RpcException error) { return RpcFailure(error); }
    }

    [HttpGet("/mail/{id:long}/attachments/{attachmentId}")]
    [HttpGet("/api/webmail/mail/{id:long}/attachments/{attachmentId}", Name = "WebmailAttachment")]
    public async Task<IActionResult> Download(long id, string attachmentId, [FromQuery] string? preview,
        [FromQuery] string? inline, CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (id <= 0 || attachmentId.Length > 32) return Failure(400, "附件标识无效。");
        try
        {
            using var call = client.DownloadAttachment(new DownloadAttachmentRequest
            {
                MessageId = id,
                AttachmentId = attachmentId
            }, session.Call(token, timeoutSeconds: 600));
            var stream = call.ResponseStream;
            if (!await stream.MoveNext(token) || stream.Current.Attachment is not { } attachment)
                return Failure(502, "邮件服务未返回附件信息。");

            var previewType = inline == "1" ? InlineImageType(attachment)
                : preview == "1" ? AttachmentPreviewType(attachment.FileName) : null;
            var disposition = new ContentDispositionHeaderValue(previewType is null ? "attachment" : "inline");
            disposition.SetHttpFileName(attachment.FileName);
            Response.Headers.ContentDisposition = disposition.ToString();
            Response.ContentType = previewType ?? "application/octet-stream";
            if (previewType is not null)
            {
                // Native viewers load the attachment URL as media or a document object.
                Response.Headers["Content-Security-Policy"] =
                    "default-src 'none'; img-src 'self'; media-src 'self'; object-src 'self'; frame-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            }
            await WriteMailBytesAsync(stream, token);
            return new EmptyResult();
        }
        catch (RpcException error)
        {
            if (Response.HasStarted)
            {
                logger.LogWarning("Attachment download interrupted with gRPC status {Status}.", error.StatusCode);
                HttpContext.Abort();
                return new EmptyResult();
            }
            Response.Headers.Remove(HeaderNames.ContentDisposition);
            Response.ContentType = null;
            return RpcFailure(error);
        }
    }

    private static string? AttachmentPreviewType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jfif" => "image/jpeg",
        ".png" => "image/png",
        ".apng" => "image/apng",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".bmp" => "image/bmp",
        ".ico" => "image/x-icon",
        ".pdf" => "application/pdf",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        _ => null
    };

    private static string? InlineImageType(Attachment attachment)
    {
        if (string.IsNullOrWhiteSpace(attachment.ContentId)) return null;
        var type = attachment.ContentType.ToLowerInvariant();
        return type switch
        {
            "image/jpeg" or "image/pjpeg" => "image/jpeg",
            "image/png" or "image/x-png" => "image/png",
            "image/apng" or "image/gif" or "image/webp" or "image/avif" or "image/bmp" => type,
            "image/x-ms-bmp" => "image/bmp",
            "image/vnd.microsoft.icon" or "image/x-icon" => "image/x-icon",
            _ => null
        };
    }

    private async Task WriteMailBytesAsync(IAsyncStreamReader<AttachmentChunk> stream, CancellationToken token)
    {
        while (await stream.MoveNext(token))
        {
            if (stream.Current.PayloadCase != AttachmentChunk.PayloadOneofCase.Data)
                throw new RpcException(new Status(RpcCode.DataLoss, "Invalid mail content frame."));
            await Response.Body.WriteAsync(stream.Current.Data.Memory, token);
        }
    }

    [Route("/error")]
    public IActionResult Error() => Failure(500, "暂时无法处理请求，请稍后重试。");

    private async Task<IActionResult> LoadMailboxAsync(BrowserSession session, MailNavigation navigation, MailQuery query,
        ReaderPage? reader, CancellationToken token)
    {
        if (query.Folder is not null && navigation.Folders.All(x => x.Id != query.Folder))
            return Failure(404, "此文件夹不可用。");
        query.Folder ??= navigation.SelectedFolder;

        MessagePage page = new();
        if (query.Search)
        {
            if (!query.TryCreateSearch(out var request)) return Failure(400, "搜索条件无效，请检查日期、状态和关键词长度。");
            using var call = client.SearchMessagesAsync(request, session.Call(token));
            page = await call.ResponseAsync;
        }
        else if (query.Folder is { } folder)
        {
            using var call = client.ListMessagesAsync(new ListMessagesRequest
            {
                FolderId = folder,
                Cursor = query.Cursor ?? "",
                PageSize = query.PageSize ?? 0
            }, session.Call(token));
            page = await call.ResponseAsync;
        }
        var selectedFolder = navigation.Folders.FirstOrDefault(folder => folder.Id == query.Folder);
        var listTitle = query.Search ? "搜索结果" : selectedFolder is null ? "邮箱" : MailDisplay.FolderName(selectedFolder.Name);
        return Ok(new
        {
            navigation.Address,
            navigation.SharedAddresses,
            selectedFolder = query.Folder is { } selectedId ? MailDisplay.Id(selectedId) : null,
            folders = navigation.Folders.Select(folder => new
            {
                id = MailDisplay.Id(folder.Id),
                name = MailDisplay.FolderName(folder.Name),
                icon = MailDisplay.FolderIcon(folder.Name),
                folder.CanDelete,
                folder.TotalCount,
                folder.UnreadCount,
                url = InboxUrl(new MailQuery { Folder = folder.Id, PageSize = query.PageSize })
            }).ToArray(),
            query = new { query.Search, query.Scope, query.Keyword, query.Subject, query.From, query.Recipient,
                query.Since, query.Until, query.Unread, query.HasFilters },
            listTitle,
            title = reader is not null && !string.IsNullOrWhiteSpace(reader.Message.Summary.Subject)
                ? reader.Message.Summary.Subject : listTitle,
            listUrl = InboxUrl(query, query.Cursor),
            clearUrl = InboxUrl(new MailQuery { Folder = query.Folder, PageSize = query.PageSize }),
            firstUrl = query.Cursor is not null ? InboxUrl(query) : null,
            nextUrl = page.NextCursor.Length > 0 ? InboxUrl(query, page.NextCursor) : null,
            messages = page.Messages.Select(message => new
            {
                id = MailDisplay.Id(message.Id),
                message.From,
                message.MailboxAddress,
                sender = MailDisplay.Sender(message.From),
                message.Subject,
                message.To,
                message.Unread, message.Starred, message.FlagColor,
                folder = MailDisplay.FolderName(message.FolderName),
                date = message.InternalDate.ToDateTimeOffset(),
                url = ReadUrl(message.Id, query)
            }).ToArray(),
            reader = reader is null ? null : ReaderResponse(reader.Message, reader.ReturnUrl),
            csrfToken = CsrfToken()
        });
    }

    private object ReaderResponse(MessageDetail message, string? returnUrl = null)
    {
        var summary = message.Summary;
        var inlineImages = new Dictionary<string, Attachment>(StringComparer.OrdinalIgnoreCase);
        foreach (var attachment in message.Attachments.Concat(message.InlineImages))
        {
            if (InlineImageType(attachment) is not null)
                inlineImages.TryAdd(attachment.ContentId.Trim().Trim('<', '>'), attachment);
        }
        var renderedImages = new HashSet<string>(StringComparer.Ordinal);
        var htmlDocument = MailHtml.CreateFragment(message.HtmlBody, cid =>
        {
            if (!inlineImages.TryGetValue(cid, out var attachment)) return null;
            var url = Url.RouteUrl("WebmailAttachment", new { id = summary.Id, attachmentId = attachment.Id, inline = 1 });
            if (url is not null) renderedImages.Add(attachment.Id);
            return url;
        });
        return new
        {
            id = MailDisplay.Id(summary.Id),
            summary.Subject,
            summary.From,
            summary.MailboxAddress,
            summary.To,
            summary.Cc,
            message.Bcc,
            sender = MailDisplay.Sender(summary.From),
            folder = MailDisplay.FolderName(summary.FolderName),
            date = summary.InternalDate.ToDateTimeOffset(),
            returnUrl,
            size = MailDisplay.FileSize(summary.Size),
            summary.Unread, message.Starred, summary.FlagColor, message.Draft, message.DraftBcc, message.DraftBody, message.DraftSource,
            message.DraftUrgent, message.DraftSendAt, message.DraftMode, message.DraftQuote, message.DraftReceipt, message.DraftPlain, message.ReplyAddress, message.ReplyCc,
            message.ReceiptRequested, message.HasUnsubscribe, message.Contacts,
            invitation = message.Invitation,
            message.TextBody,
            htmlDocument,
            message.BodyTruncated,
            attachments = message.Attachments.Select(attachment => new
            {
                attachment.Id,
                name = attachment.FileName,
                size = attachment.HasSize ? attachment.Size : (long?)null,
                sizeLabel = attachment.HasSize ? MailDisplay.AttachmentSize(attachment.Size) : null,
                inline = renderedImages.Contains(attachment.Id),
                url = Url.RouteUrl("WebmailAttachment", new { id = summary.Id, attachmentId = attachment.Id }),
                previewUrl = AttachmentPreviewType(attachment.FileName) is not null
                    ? Url.RouteUrl("WebmailAttachment", new { id = summary.Id, attachmentId = attachment.Id, preview = 1 })
                    : null
            }).ToArray()
        };
    }

    private string ReadUrl(long id, MailQuery query)
    {
        var values = query.LinkValues(query.Cursor);
        values["id"] = MailDisplay.Id(id);
        return Url.RouteUrl(ReadPageRoute, values)!;
    }

    private string InboxUrl(MailQuery query, string? cursor = null) => Url.RouteUrl(InboxPageRoute, query.LinkValues(cursor))!;

    private string? CsrfToken() => antiforgery.GetAndStoreTokens(HttpContext).RequestToken;

    private bool ValidQuery(MailQuery query) => ModelState.IsValid && query.Folder is not <= 0 &&
        query.Cursor?.Length is not > 1024 && query.PageSize is not (< 1 or > 50);

    private async Task<MailNavigation> LoadNavigationAsync(BrowserSession session, long? folderId, CancellationToken token)
    {
        using var account = client.GetSessionAsync(new Empty(), session.Call(token));
        using var folders = client.ListFoldersAsync(new Empty(), session.Call(token));
        await Task.WhenAll(account.ResponseAsync, folders.ResponseAsync);
        var list = (await folders.ResponseAsync).Folders;
        var selected = folderId ?? list.FirstOrDefault(x => x.Name.Equals("INBOX", StringComparison.OrdinalIgnoreCase))?.Id
            ?? list.FirstOrDefault()?.Id;
        var identity = await account.ResponseAsync;
        return new MailNavigation(identity.Address, list, selected, identity.SharedAddresses);
    }

    private IActionResult RequireLogin()
    {
        var expired = Request.Cookies.ContainsKey(BrowserSessions.CookieName);
        sessions.End(HttpContext);
        return Unauthorized(new { expired, message = "请登录邮箱。" });
    }

    private IActionResult Failure(int status, string message) =>
        StatusCode(status, new { message, hasSession = sessions.Read(HttpContext) is not null });

    private IActionResult RpcFailure(RpcException error) => error.StatusCode switch
    {
        RpcCode.Unauthenticated => RequireLogin(),
        RpcCode.NotFound or RpcCode.PermissionDenied => Failure(404, "此邮件、文件夹或附件不可用。"),
        RpcCode.Aborted => Failure(409, "内容已更新，请刷新后重试。"),
        RpcCode.FailedPrecondition => Failure(400, "当前邮件或文件夹无法执行此操作。"),
        RpcCode.Unimplemented => Failure(501, "请先升级邮件服务器再使用此功能。"),
        RpcCode.InvalidArgument => Failure(400, "请检查输入内容、地址格式或分页参数。"),
        RpcCode.ResourceExhausted => Failure(429, "邮件服务当前繁忙，请稍后重试。"),
        RpcCode.Unavailable or RpcCode.DeadlineExceeded => Failure(503, "暂时无法连接邮件服务，请稍后重试。"),
        _ => Failure(502, "邮件服务未能完成请求。")
    };
}

public sealed record WebmailAction(string? Action, string[]? Ids, string? FlagColor = null);
