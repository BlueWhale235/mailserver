using System.Net;
using System.Net.Sockets;
using System.Text;
using MailServer.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace MailServer.Smtp;

public sealed class DevelopmentInboxOptions
{
    public const string SectionName = "DevelopmentInbox";
    public bool Enabled { get; set; }
    public int SmtpPort { get; set; } = 2526;
}

public sealed class DevelopmentInboxSmtpService(DevelopmentInboxStore inboxes,
    IOptions<DevelopmentInboxOptions> options, ILogger<DevelopmentInboxSmtpService> logger) : BackgroundService
{
    internal const int MaximumMessageBytes = 1024 * 1024;
    private const int MaximumClients = 8;
    private const int MaximumBodyCharacters = 32 * 1024;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] CrLf = "\r\n"u8.ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var listener = new TcpListener(IPAddress.Loopback, options.Value.SmtpPort);
        listener.Start(MaximumClients);
        logger.LogInformation("Development inbox SMTP listening on {Endpoint}", listener.LocalEndpoint);
        var active = new List<Task>();
        var sweep = SweepAsync(shutdown.Token);
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(shutdown.Token);
                active.RemoveAll(task => task.IsCompletedSuccessfully);
                if (active.Count >= MaximumClients)
                {
                    client.Dispose();
                    continue;
                }
                active.Add(HandleConnectionAsync(client, shutdown.Token));
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            listener.Stop();
            await shutdown.CancelAsync();
            try { await sweep; }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            await Task.WhenAll(active);
        }
    }

    private async Task SweepAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(token)) inboxes.SweepExpired();
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken stoppingToken)
    {
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            deadline.CancelAfter(TimeSpan.FromMinutes(1));
            try { await RunSessionAsync(client.GetStream(), deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (InvalidDataException) { }
            catch (TimeoutException) { }
            catch (Exception error)
            {
                logger.LogWarning("Development inbox SMTP session ended with {ErrorType}", error.GetType().Name);
            }
        }
    }

    private async Task RunSessionAsync(NetworkStream stream, CancellationToken token)
    {
        using var reader = new BufferedProtocolReader(stream);
        await ReplyAsync(stream, "220 inbox.test SMTP development capture", token);
        var greeted = false;
        string? sender = null;
        Guid? recipient = null;
        while (await reader.ReadLineAsync(512, true, IoTimeout, token) is { } raw)
        {
            var line = Encoding.ASCII.GetString(raw.Span);
            var separator = line.IndexOf(' ');
            var verb = (separator < 0 ? line : line[..separator]).ToUpperInvariant();
            var argument = separator < 0 ? string.Empty : line[(separator + 1)..].Trim();
            string reply;
            switch (verb)
            {
                case "EHLO" or "HELO" when argument.Length != 0:
                    greeted = true;
                    sender = null;
                    recipient = null;
                    reply = verb == "EHLO" ? $"250-inbox.test\r\n250-8BITMIME\r\n250 SIZE {MaximumMessageBytes}" : "250 inbox.test";
                    break;
                case "EHLO" or "HELO":
                    reply = "501 Greeting hostname required";
                    break;
                case "MAIL" when greeted:
                    recipient = null;
                    sender = SmtpServerService.TryParsePathAndParameters(argument, "FROM:", true, out var from, out _)
                        ? from : null;
                    reply = sender is null ? "501 Expected MAIL FROM:<address>" : "250 Sender accepted";
                    break;
                case "RCPT" when sender is not null:
                    if (!SmtpServerService.TryParsePathAndParameters(argument, "TO:", false, out var address, out _))
                    {
                        reply = "501 Expected RCPT TO:<address>";
                        break;
                    }
                    var resolved = inboxes.ResolveRecipient(address);
                    if (resolved is null) reply = "550 Unknown or expired development inbox";
                    else if (recipient is not null && recipient != resolved) reply = "452 One development inbox per message";
                    else
                    {
                        recipient = resolved;
                        reply = "250 Recipient accepted";
                    }
                    break;
                case "DATA" when sender is not null && recipient is not null && argument.Length == 0:
                    await ReplyAsync(stream, "354 End data with <CRLF>.<CRLF>", token);
                    using (var content = await ReadMessageAsync(reader, token))
                    {
                        if (content is null)
                        {
                            await ReplyAsync(stream, "552 Message exceeds the development inbox limit", token);
                            return;
                        }
                        try
                        {
                            var captured = await ParseAsync(content, sender, token);
                            reply = inboxes.TryAppend(recipient.Value, captured)
                                ? "250 Captured"
                                : "452 Development inbox is full or expired";
                        }
                        catch (FormatException) { reply = "554 Invalid MIME message"; }
                    }
                    sender = null;
                    recipient = null;
                    break;
                case "MAIL" or "RCPT" or "DATA":
                    reply = "503 Bad sequence of commands";
                    break;
                case "RSET":
                    sender = null;
                    recipient = null;
                    reply = "250 Reset";
                    break;
                case "NOOP":
                    reply = "250 OK";
                    break;
                case "QUIT":
                    await ReplyAsync(stream, "221 Closing connection", token);
                    return;
                default:
                    reply = "502 Command not implemented";
                    break;
            }
            await ReplyAsync(stream, reply, token);
        }
    }

    private static async Task<MemoryStream?> ReadMessageAsync(BufferedProtocolReader reader, CancellationToken token)
    {
        var content = new MemoryStream();
        try
        {
            while (await reader.ReadLineAsync(MaximumMessageBytes, true, IoTimeout, token) is { } line)
            {
                if (line.Span.SequenceEqual("."u8))
                {
                    content.Position = 0;
                    return content;
                }
                if (line.Span.StartsWith("."u8)) line = line[1..];
                if (content.Length + line.Length + CrLf.Length > MaximumMessageBytes)
                {
                    content.Dispose();
                    return null;
                }
                content.Write(line.Span);
                content.Write(CrLf);
            }
            throw new EndOfStreamException();
        }
        catch
        {
            content.Dispose();
            throw;
        }
    }

    private static async Task<DevelopmentInboxMessage> ParseAsync(Stream content, string sender, CancellationToken token)
    {
        var parserOptions = ParserOptions.Default.Clone();
        parserOptions.MaxMimeDepth = 32;
        using var message = await MimeMessage.LoadAsync(parserOptions, content, token);
        var truncated = false;
        string? Limit(string? value, int length)
        {
            if (value is null || value.Length <= length) return value;
            truncated = true;
            return value[..(char.IsHighSurrogate(value[length - 1]) ? length - 1 : length)];
        }

        var subject = Limit(message.Subject, 512) ?? string.Empty;
        var text = Limit(message.TextBody, MaximumBodyCharacters);
        var html = Limit(message.HtmlBody, MaximumBodyCharacters);
        var names = message.Attachments.Take(33)
            .Select(part => part.ContentDisposition?.FileName ?? part.ContentType.Name ?? "attachment")
            .Select(name => Limit(name, 255)!)
            .ToArray();
        return new(0, sender, subject, text, html, names.Length > 32 ? names[..32] : names,
            truncated || names.Length > 32, default);
    }

    private static ValueTask ReplyAsync(Stream stream, string reply, CancellationToken token) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(reply + "\r\n"), token);
}
