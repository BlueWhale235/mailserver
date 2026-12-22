using System.Globalization;
using System.Net;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.Webmail;
using MailServer.Webmail.V1;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using MimeKit.Utils;

namespace MailServer.Api;

internal sealed partial class WebmailGrpcService
{
    private const int FileBudget = 10 * 1024 * 1024;
    private static string Encode(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string Lines(string s) => Encode(s).ReplaceLineEndings("<br>");

    // Reconstruct a small formatting-only subset. Do not forward active content, tracking URLs or CSS.
    private static void AppendSafe(INode node, StringBuilder html, int depth, BodyBuilder builder)
    {
        if (depth > 60 || html.Length > 3_000_000) throw WebmailMailbox.Invalid("Quote is too large.");
        if (node is IText text) { html.Append(Encode(text.Data)); return; }
        if (node is not IElement element || element.NamespaceUri != "http://www.w3.org/1999/xhtml") return;
        var tag = element.LocalName;
        if (tag is "script" or "style" or "template" or "iframe" or "object" or "form" or "noscript" or "textarea") return;
        if (tag == "img")
        {
            var src = element.GetAttribute("src");
            if (!EditorFormat.IsImage(src)) { html.Append(Encode(element.GetAttribute("alt"))); return; }
            var mime = src[5..src.IndexOf(';')];
            if (builder.LinkedResources.Count >= 128) throw WebmailMailbox.Invalid("Too many inline images.");
            var resource = builder.LinkedResources.Add("inline." + mime[6..],
                Convert.FromBase64String(src[(src.IndexOf(',') + 1)..]), MimeKit.ContentType.Parse(mime));
            resource.ContentId = MimeUtils.GenerateMessageId();
            resource.ContentType.Name = null;
            resource.ContentDisposition = null;
            html.Append("<img alt=\"正文图片\" style=\"max-width:100%\" src=\"cid:").Append(Encode(resource.ContentId)).Append("\">");
            return;
        }
        var keep = tag is "p" or "div" or "span" or "b" or "strong" or "i" or "em" or "u" or "s" or "ol" or "ul" or "li"
            or "pre" or "code" or "table" or "tbody" or "thead" or "tr" or "td" or "th" or "blockquote" or "h1" or "h2" or "h3" or "br" or "hr";
        if (keep)
        {
            html.Append('<').Append(tag);
            if (tag == "blockquote") html.Append(" style=\"margin:14px 0 0;padding:12px 0 4px 16px;border-left:3px solid #9aaec7\"");
            else EditorFormat.AppendStyle(html, element.GetAttribute("style"));
            html.Append('>');
        }
        foreach (var child in element.ChildNodes) AppendSafe(child, html, depth + 1, builder);
        if (keep && tag is not ("br" or "hr")) html.Append("</").Append(tag).Append('>');
    }

    internal static BodyBuilder ComposeBody(string text, MimeMessage? original, bool plainQuote = false, string rich = "", string? resolved = null)
    {
        var body = new BodyBuilder
        {
            TextBody = text,
            HtmlBody = "<div style=\"font:15px/1.65 Arial,sans-serif;white-space:pre-wrap\">" + Lines(text) + "</div>"
        };
        if (rich.Length > 0)
        {
            using var edited = new HtmlParser().ParseDocument(rich);
            var safe = new StringBuilder();
            if (edited.Body != null) AppendSafe(edited.Body, safe, 0, body);
            body.HtmlBody = "<div style=\"white-space:pre-wrap\">" + safe + "</div>";
        }
        if (original is null) return body;
        var quote = new StringBuilder();
        var source = resolved ?? original.HtmlBody;
        if (source?.Length > BodyLimit || original.TextBody?.Length > BodyLimit)
            throw WebmailMailbox.Invalid("Quote is too large.");
        if (!string.IsNullOrWhiteSpace(source))
        {
            using var document = new HtmlParser().ParseDocument(source);
            if (document.Body != null) AppendSafe(document.Body, quote, 0, plainQuote ? new BodyBuilder() : body);
        }
        var plain = original.TextBody ?? SystemSettingsService.HtmlToPlainText(quote.ToString());
        if (plainQuote)
        {
            var quoted = original.From + " 写道：\n>>> " + plain.ReplaceLineEndings("\n>>> ");
            body.TextBody += "\n\n" + quoted;
            if (rich.Length == 0) body.HtmlBody = null;
            else body.HtmlBody += "<pre>" + Lines(quoted) + "</pre>";
            return body;
        }
        if (quote.Length == 0) quote.Append(Lines(plain));
        var date = original.Date == DateTimeOffset.MinValue ? "" : original.Date.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);
        var lines = new[] { ("发件人", original.From.ToString()), ("发送时间", date), ("收件人", original.To.ToString()),
            ("抄送", original.Cc.ToString()), ("主题", original.Subject ?? "") }.Where(x => x.Item2.Length > 0).ToArray();
        var header = string.Join("<br>", lines.Select(x => $"<b>{x.Item1}：</b>{Encode(x.Item2)}"));
        body.HtmlBody += "<blockquote type=\"cite\" style=\"margin:14px 0 0;padding:12px 0 4px 16px;border-left:3px solid #9aaec7\">" +
            "<div style=\"font:13px/1.7 Arial,sans-serif;color:#68768a;margin-bottom:14px\">" + header + "</div>" + quote + "</blockquote>";
        body.TextBody += "\n\n-------- 原始邮件 --------\n" + string.Join("\n", lines.Select(x => $"{x.Item1}：{x.Item2}")) + "\n\n" + plain;
        return body;
    }

    private static MailboxAddress[] ParseList(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return [];
        if (input.Length > 8192 || input.Any(char.IsControl) || !InternetAddressList.TryParse(input, out var list) ||
            list.Any(x => x is not MailboxAddress) || list.Mailboxes.Any(m => !m.Address.Contains('@') ||
                m.Address.Length > 254 || m.Address.Any(c => c > 127 || char.IsControl(c))))
            throw WebmailMailbox.Invalid("Invalid address.");
        return list.Mailboxes.ToArray();
    }

    private static async Task<BodyBuilder> BuildBodyAsync(ComposeMail request, MimeMessage mail, MimeMessage? original, CancellationToken ct)
    {
        if (request.Mode is "reply" or "all" && original?.MessageId is { Length: > 0 } parent)
        {
            mail.InReplyTo = parent;
            foreach (var reference in original.References.TakeLast(40)) mail.References.Add(reference);
            mail.References.Add(parent);
        }
        if (request.Draft)
        {
            mail.Headers.Add("X-Webmail-Source", request.Source.ToString(CultureInfo.InvariantCulture));
            mail.Headers.Add("X-Webmail-Mode", request.Mode);
            mail.Headers.Add("X-Webmail-Quote", request.Quote ? "yes" : "no");
            mail.Headers.Add("X-Webmail-Plain", request.PlainQuote ? "yes" : "no");
            mail.Headers.Add("X-Webmail-Receipt", request.Receipt ? "yes" : "no");
        }
        var quoted = request.Quote && !request.Draft ? original : null;
        var resolved = quoted == null || request.PlainQuote ? null : await ResolveInlineImagesAsync(quoted, ct);
        return ComposeBody(request.Text, quoted, request.PlainQuote, request.Html, resolved);
    }

    public override async Task<Submission> SubmitMail(ComposeMail request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        var ct = context.CancellationToken;
        if (!Guid.TryParseExact(request.RequestId, "D", out var key) ||
            request.Mode is not ("new" or "reply" or "all" or "forward") ||
            request.Subject.Length > 998 || request.Subject.Any(char.IsControl) || request.Text.Length > 262144 || request.Html.Length > BodyLimit - 1024 ||
            request.Files.Count + request.KeepAttachments.Count > 32 || request.Files.Sum(f => (long)f.Data.Length) > FileBudget)
            throw WebmailMailbox.Invalid("Invalid message.");
        var to = ParseList(request.To);
        var cc = ParseList(request.Cc);
        var bcc = ParseList(request.Bcc);
        var addresses = to.Concat(cc).Concat(bcc).Select(a => a.Address).Distinct(StringComparer.Ordinal).ToArray();
        if (addresses.Length > 100 || !request.Draft && addresses.Length == 0) throw WebmailMailbox.Invalid("Invalid recipient count.");
        var id = $"{key:N}.{user.AccountId}@{user.Address.Split('@')[^1]}";
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!request.Draft && await db.MailInteractions.AsNoTracking().AnyAsync(x =>
            x.Key == MailInteraction.KeyFor(user.AccountId, "webmail-send", id), ct))
            return new Submission { Id = id };
        using var mail = new MimeMessage { Subject = request.Subject, Date = DateTimeOffset.UtcNow, MessageId = id };
        mail.From.Add(MailboxAddress.Parse(user.Address));
        mail.To.AddRange(to);
        mail.Cc.AddRange(cc);
        if (request.Draft) mail.Bcc.AddRange(bcc);
        if (request.Receipt && !request.Draft) mail.Headers.Add("Disposition-Notification-To", user.Address);
        WebmailMailbox.MessageRow? draft = null;
        if (request.DraftId != 0)
        {
            draft = await mailbox.FindMessageAsync(user.AccountId, request.DraftId, ct);
            if (!draft.FolderName.Equals("Drafts", StringComparison.OrdinalIgnoreCase)) throw WebmailMailbox.NotFound();
        }
        var source = request.Mode == "new" ? null : await mailbox.FindMessageAsync(user.AccountId, request.Source, ct);
        await using var stream = source == null ? null : await mailbox.OpenAsync(source, ct);
        using var original = stream == null ? null : await ReadMimeAsync(stream, ct);
        var body = await BuildBodyAsync(request, mail, original, ct);
        var budget = FileBudget;
        foreach (var upload in request.Files)
        {
            if (upload.Name.Length is 0 or > 255 || upload.Name.Any(char.IsControl)) throw WebmailMailbox.Invalid("Invalid file name.");
            budget -= upload.Data.Length;
            body.Attachments.Add(mimeInspection.SanitizeFileName(upload.Name), upload.Data.ToByteArray());
        }
        if (request.KeepAttachments.Count > 0)
        {
            var owner = draft ?? (request.Mode == "forward" ? source : null) ?? throw WebmailMailbox.Invalid("Invalid attachment.");
            await using var input = await mailbox.OpenAsync(owner, ct);
            using var previous = await ReadMimeAsync(input, ct);
            var keep = request.KeepAttachments.ToHashSet();
            var index = 0;
            foreach (var entity in AttachmentParts(previous.Body).Where(IsFileAttachment))
            {
                var aid = AttachmentId(owner.Id, index++);
                if (!keep.Remove(aid)) continue;
                using var buffer = new MemoryStream();
                if (entity is MimePart part) await part.Content!.DecodeToAsync(buffer, ct);
                else if (entity is MessagePart nested) await nested.Message!.WriteToAsync(buffer, ct);
                budget -= checked((int)buffer.Length);
                if (budget < 0) throw WebmailMailbox.Invalid("Attachments exceed 10 MiB.");
                body.Attachments.Add(DescribeAttachment(entity, aid).FileName, buffer.ToArray());
            }
            if (keep.Count != 0) throw WebmailMailbox.NotFound();
        }
        mail.Body = body.ToMessageBody();
        await using var bytes = new MemoryStream();
        await mail.WriteToAsync(bytes, ct);
        bytes.Position = 0;
        try
        {
            if (request.Draft)
            {
                await mailboxes.EnsureDefaultFoldersAsync(user.AccountId, ct);
                var appended = await mailboxes.AppendAsync(user.AccountId, "Drafts", bytes, ["\\Draft", "\\Seen"], null, ct);
                id = appended.Item.Id.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                await inbound.AcceptAsync(new InboundEnvelope(user.Address, addresses, user.Address, "local", "localhost", user.AccountId)
                {
                    SourceType = "webmail", Interaction = new(user.AccountId, "webmail-send", id, 0, "queued")
                }, bytes, ct);
            }
        }
        catch (Exception e) when (e is MailboxQuotaExceededException or DomainQuotaExceededException)
        { throw new RpcException(new Status(StatusCode.ResourceExhausted, "Mailbox quota exceeded.")); }
        if (draft != null)
        {
            try { await ChangeAsync(user.AccountId, new MailChange { MessageId = draft.Id, Action = "trash" }, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            { context.GetHttpContext().RequestServices.GetRequiredService<ILogger<WebmailGrpcService>>().LogWarning(e, "Previous draft cleanup failed."); }
        }
        return new Submission { Id = id, Draft = request.Draft };
    }

    public override async Task<Empty> DeleteFolder(DeleteFolderRequest request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        try
        {
            await folderManagement.DeleteUserFolderAsync(user.AccountId, request.FolderId, context.CancellationToken);
            return new Empty();
        }
        catch (KeyNotFoundException) { throw WebmailMailbox.NotFound(); }
        catch (InvalidOperationException) { throw WebmailMailbox.Invalid("Cannot delete this folder."); }
    }

    public override async Task<Empty> CreateFolder(NewFolder request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 80 || request.Name.Any(char.IsControl))
            throw WebmailMailbox.Invalid("Invalid folder.");
        try { await mailboxes.CreateAsync(user.AccountId, request.Name.Trim(), context.CancellationToken); }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException)
        { throw WebmailMailbox.Invalid("Invalid folder."); }
        return new Empty();
    }

    public override async Task<Empty> UpdateMail(MailChange request, ServerCallContext context)
    {
        var user = await RequireUserAsync(context);
        await ChangeAsync(user.AccountId, request, context.CancellationToken);
        return new Empty();
    }

    private async Task ChangeAsync(long accountId, MailChange change, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var item = await db.MailboxMessages.AsNoTracking().Where(x => x.Mailbox.AccountId == accountId && x.Id == change.MessageId)
            .Select(x => new { x.MailboxId, x.Uid }).SingleOrDefaultAsync(ct) ?? throw WebmailMailbox.NotFound();
        var uid = item.Uid.ToString(CultureInfo.InvariantCulture);
        if (change.Action is "seen" or "unseen" or "star" or "unstar")
        {
            await mailboxes.StoreFlagsAsync(item.MailboxId, uid, true, change.Action.StartsWith("un") ? "-FLAGS" : "+FLAGS",
                [change.Action.EndsWith("star") ? "\\Flagged" : "\\Seen"], ct);
            return;
        }
        if (change.Action is not ("trash" or "archive" or "move")) throw WebmailMailbox.Invalid("Unknown action.");
        var target = change.Action switch { "trash" => "Trash", "archive" => "Archives", _ => "" };
        var folders = await mailboxes.ListAsync(accountId, ct);
        var destination = folders.FirstOrDefault(f => change.Action == "move" ? f.Id == change.FolderId :
            f.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (destination == null && target != "") destination = await mailboxes.CreateAsync(accountId, target, ct);
        if (destination == null) throw WebmailMailbox.NotFound();
        if (destination.Id != item.MailboxId)
            await mailboxes.CopyAsync(item.MailboxId, uid, true, destination.Name, true, ct);
    }
}
