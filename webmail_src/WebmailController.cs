using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MailServer.Webmail.V1;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;
using MailboxRpc = MailServer.Webmail.V1.Webmail.WebmailClient;
using RpcCode = Grpc.Core.StatusCode;

namespace Webmail.Gateway;

public sealed class WebmailController(
    MailboxRpc client, BrowserSessions sessions, IAntiforgery antiforgery, ILogger<WebmailController> logger) : ControllerBase
{
    internal const string InboxPageRoute = "WebmailInboxPage";
    internal const string ReadPageRoute = "WebmailReadPage";

    [HttpGet("/api/webmail/session")]
    public IActionResult GetSession()
    {
        var authenticated = sessions.Read(HttpContext) is not null;
        var expired = !authenticated && Request.Cookies.ContainsKey(BrowserSessions.CookieName);
        if (expired) sessions.End(HttpContext);
        return Ok(new { authenticated, expired, csrfToken = CsrfToken() });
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
            using var call = client.LoginAsync(new LoginRequest { Address = address, Password = password },
                deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
            var result = await call.ResponseAsync;
            if (!sessions.Start(HttpContext, new BrowserSession(result.Credential, result.Session.ExpiresAt.ToDateTimeOffset())))
                return Failure(StatusCodes.Status503ServiceUnavailable, "暂时无法建立会话，请稍后重试。");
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
        sessions.End(HttpContext);
        return NoContent();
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

    [HttpGet("/mail/{id:long}/attachments/{attachmentId}")]
    [HttpGet("/api/webmail/mail/{id:long}/attachments/{attachmentId}", Name = "WebmailAttachment")]
    public async Task<IActionResult> Download(long id, string attachmentId, CancellationToken token)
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

            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(attachment.FileName);
            Response.Headers.ContentDisposition = disposition.ToString();
            Response.ContentType = "application/octet-stream";
            while (await stream.MoveNext(token))
            {
                if (stream.Current.PayloadCase != AttachmentChunk.PayloadOneofCase.Data)
                    throw new RpcException(new Status(RpcCode.DataLoss, "Invalid attachment frame."));
                await Response.Body.WriteAsync(stream.Current.Data.Memory, token);
            }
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
                Cursor = query.Cursor ?? ""
            }, session.Call(token));
            page = await call.ResponseAsync;
        }
        var selectedFolder = navigation.Folders.FirstOrDefault(folder => folder.Id == query.Folder);
        var listTitle = query.Search ? "搜索结果" : selectedFolder is null ? "邮箱" : MailDisplay.FolderName(selectedFolder.Name);
        return Ok(new
        {
            navigation.Address,
            selectedFolder = query.Folder is { } selectedId ? MailDisplay.Id(selectedId) : null,
            folders = navigation.Folders.Select(folder => new
            {
                id = MailDisplay.Id(folder.Id),
                name = MailDisplay.FolderName(folder.Name),
                icon = MailDisplay.FolderIcon(folder.Name),
                folder.TotalCount,
                folder.UnreadCount,
                url = InboxUrl(new MailQuery { Folder = folder.Id })
            }).ToArray(),
            query = new { query.Search, query.Scope, query.Keyword, query.Subject, query.From, query.Recipient,
                query.Since, query.Until, query.Unread, query.HasFilters },
            listTitle,
            title = reader is not null && !string.IsNullOrWhiteSpace(reader.Message.Summary.Subject)
                ? reader.Message.Summary.Subject : listTitle,
            listUrl = InboxUrl(query, query.Cursor),
            clearUrl = InboxUrl(new MailQuery { Folder = query.Folder }),
            firstUrl = query.Cursor is not null ? InboxUrl(query) : null,
            nextUrl = page.NextCursor.Length > 0 ? InboxUrl(query, page.NextCursor) : null,
            messages = page.Messages.Select(message => new
            {
                id = MailDisplay.Id(message.Id),
                message.From,
                sender = MailDisplay.Sender(message.From),
                message.Subject,
                message.Unread,
                folder = MailDisplay.FolderName(message.FolderName),
                date = message.InternalDate.ToDateTimeOffset(),
                url = ReadUrl(message.Id, query)
            }).ToArray(),
            reader = reader is null ? null : ReaderResponse(reader),
            csrfToken = CsrfToken()
        });
    }

    private object ReaderResponse(ReaderPage reader)
    {
        var message = reader.Message;
        var summary = message.Summary;
        return new
        {
            id = MailDisplay.Id(summary.Id),
            summary.Subject,
            summary.From,
            summary.To,
            summary.Cc,
            sender = MailDisplay.Sender(summary.From),
            folder = MailDisplay.FolderName(summary.FolderName),
            date = summary.InternalDate.ToDateTimeOffset(),
            size = MailDisplay.FileSize(summary.Size),
            message.TextBody,
            htmlDocument = MailHtml.CreateDocument(message.HtmlBody),
            message.BodyTruncated,
            reader.ReturnUrl,
            attachments = message.Attachments.Select(attachment => new
            {
                attachment.Id,
                name = attachment.FileName,
                url = Url.RouteUrl("WebmailAttachment", new { id = summary.Id, attachmentId = attachment.Id })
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
        query.Cursor?.Length is not > 1024;

    private async Task<MailNavigation> LoadNavigationAsync(BrowserSession session, long? folderId, CancellationToken token)
    {
        using var account = client.GetSessionAsync(new Empty(), session.Call(token));
        using var folders = client.ListFoldersAsync(new Empty(), session.Call(token));
        await Task.WhenAll(account.ResponseAsync, folders.ResponseAsync);
        var list = (await folders.ResponseAsync).Folders;
        var selected = folderId ?? list.FirstOrDefault(x => x.Name.Equals("INBOX", StringComparison.OrdinalIgnoreCase))?.Id
            ?? list.FirstOrDefault()?.Id;
        return new MailNavigation((await account.ResponseAsync).Address, list, selected);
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
        RpcCode.InvalidArgument => Failure(400, "请求参数或分页游标无效，请返回列表重试。"),
        RpcCode.ResourceExhausted => Failure(429, "邮件服务当前繁忙，请稍后重试。"),
        RpcCode.Unavailable or RpcCode.DeadlineExceeded => Failure(503, "暂时无法连接邮件服务，请稍后重试。"),
        _ => Failure(502, "邮件服务未能完成请求。")
    };
}
