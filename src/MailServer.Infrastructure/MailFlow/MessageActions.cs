using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using MimeKit.Utils;
using System.Net;
using System.Net.Sockets;

namespace MailServer.Infrastructure;

public sealed class MessageActions(IDbContextFactory<MailDbContext> factory, IInboundMessageService inbound,
    InboundAuthentication authentication)
{
    public async Task<bool> ReceiptAsync(long id, string actor, string sender, MimeMessage original, bool confirm,
        CancellationToken token)
    {
        var request = original.Headers["Disposition-Notification-To"];
        if (original.MessageId is not { Length: > 0 and <= 255 } key || key.Any(char.IsControl) ||
            !MailboxAddress.TryParse(request ?? "", out var target) ||
            !target.Address.Equals(sender, StringComparison.Ordinal) || original.Headers.Contains("Auto-Submitted") ||
            original.Headers.Count(h => h.Field.Equals("Disposition-Notification-To", StringComparison.OrdinalIgnoreCase)) != 1)
            return false;
        await using var db = await factory.CreateDbContextAsync(token);
        if (await db.MailInteractions.FindAsync([MailInteraction.KeyFor(id, "mdn", key)], token) != null) return false;
        var write = new InteractionWrite(id, "mdn", key, 0, confirm ? "sent" : "declined");
        if (!confirm)
        {
            await MailInteraction.ApplyAsync(db, write, token);
            await db.SaveChangesAsync(token);
            return false;
        }
        var status = new MessageDispositionNotification();
        status.Fields.Add("Final-Recipient", "rfc822; " + actor);
        status.Fields.Add("Original-Message-ID", "<" + key + ">");
        status.Fields.Add("Disposition", "manual-action/MDN-sent-manually; displayed");
        using var receipt = new MimeMessage
        {
            From = { MailboxAddress.Parse(actor) }, To = { target }, Date = DateTimeOffset.UtcNow,
            MessageId = MimeUtils.GenerateMessageId(), Subject = "阅读回执",
            Body = new MultipartReport("disposition-notification", new TextPart("plain") { Text = "邮件已显示。" }, status)
        };
        receipt.Headers.Add("Auto-Submitted", "auto-replied");
        await using var bytes = new MemoryStream();
        await receipt.WriteToAsync(bytes, token);
        bytes.Position = 0;
        await inbound.AcceptAsync(new InboundEnvelope("", [target.Address], actor, "local", "localhost")
            { SourceType = "mdn", Interaction = write }, bytes, token);
        return true;
    }

    public static Uri? UnsubscribeUri(MimeMessage message)
    {
        if (message.Headers.Count(h => h.Field.Equals("List-Unsubscribe", StringComparison.OrdinalIgnoreCase)) != 1 ||
            message.Headers.Count(h => h.Field.Equals("List-Unsubscribe-Post", StringComparison.OrdinalIgnoreCase)) != 1 ||
            message.Headers["List-Unsubscribe-Post"]?.Trim() != "List-Unsubscribe=One-Click") return null;
        var links = message.Headers["List-Unsubscribe"]!.Split(',').Select(x => x.Trim())
            .Where(x => x.StartsWith("<https://", StringComparison.OrdinalIgnoreCase) && x.EndsWith('>')).ToArray();
        return links.Length == 1 && links[0].Length <= 2048 && Uri.TryCreate(links[0][1..^1], UriKind.Absolute, out var uri)
            && uri.HostNameType == UriHostNameType.Dns && uri.Scheme == "https" && uri.Port == 443 &&
            uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }

    public Task<bool> UnsubscribeAsync(long id, MimeMessage message, bool confirm, CancellationToken token) =>
        UnsubscribeAsync(id, message, confirm, token, null);

    internal async Task<bool> UnsubscribeAsync(long id, MimeMessage message, bool confirm, CancellationToken token,
        HttpMessageHandler? transport)
    {
        if (!confirm || UnsubscribeUri(message) is not { } url) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        if (!(await authentication.VerifyAsync(message, deadline.Token)).SignedList) return false;
        await using var db = await factory.CreateDbContextAsync(token);
        var key = MailInteraction.KeyFor(id, "unsubscribe", url.AbsoluteUri);
        var row = await db.MailInteractions.FindAsync([key], token);
        var now = DateTimeOffset.UtcNow;
        if (row != null && (row.Payload == "sent" || !DateTimeOffset.TryParse(row.Payload, out var until) || until > now)) return false;
        // Reserve the action before HTTP, without holding database locks during DNS/TLS.
        await MailInteraction.ApplyAsync(db, new(id, "unsubscribe", url.AbsoluteUri, row?.Version ?? 0,
            now.AddMinutes(2).ToString("O")), token);
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateConcurrencyException) { return false; }
        catch (DbUpdateException)
        {
            if (await db.MailInteractions.AsNoTracking().AnyAsync(x => x.Key == key, token)) return false;
            throw;
        }
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            ConnectCallback = async (context, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
                var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork &&
                    AdminApplicationService.IsPublicAddress(a) && !a.ToString().StartsWith("192.0.0.", StringComparison.Ordinal))
                    ?? throw new HttpRequestException("No public endpoint.");
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(address, 443, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using var client = new HttpClient(transport ?? handler, disposeHandler: false);
        using var post = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["List-Unsubscribe"] = "One-Click" })
        };
        using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        var reservation = await db.MailInteractions.FindAsync([key], deadline.Token);
        reservation!.Payload = "sent";
        reservation.Version++;
        await db.SaveChangesAsync(deadline.Token);
        return true;
    }
}
