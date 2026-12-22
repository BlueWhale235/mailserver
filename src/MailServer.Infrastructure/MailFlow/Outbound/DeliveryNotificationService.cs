using MailServer.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;

namespace MailServer.Infrastructure;

public enum DeliveryNotificationKind { PermanentFailure, RetryExhausted, QuotaExceeded, Delivered, Relayed, Delayed, Vacation }

/// <summary>独立提交通知；空信封发件人确保通知不会继续产生退信。</summary>
public sealed class DeliveryNotificationService(
    IInboundMessageService inbound,
    SystemSettingsService settings,
    IConfiguration configuration,
    ILogger<DeliveryNotificationService> logger,
    IMessageContentStore? contentStore = null)
{
    public static DeliveryNotificationKind SelectKind(bool permanentFailure, string? enhancedStatusCode) =>
        (permanentFailure && enhancedStatusCode == "5.2.2") || (!permanentFailure && enhancedStatusCode == "4.2.2")
            ? DeliveryNotificationKind.QuotaExceeded
            : permanentFailure ? DeliveryNotificationKind.PermanentFailure : DeliveryNotificationKind.RetryExhausted;

    public async Task CreateAsync(string sender, string recipient, string reason, string queueId, int attempts,
        DeliveryNotificationKind kind, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sender)) return;
        try
        {
            await SubmitAsync(sender, recipient, reason, queueId, attempts, kind, null, cancellationToken);
        }
        catch (Exception exception) when (exception is MailboxQuotaExceededException or DomainQuotaExceededException)
        {
            logger.LogWarning("Delivery notification to {Sender} could not be stored because its destination quota was exceeded; reference={QueueId}.", sender, queueId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Unable to create delivery notification to {Sender}; reference={QueueId}.", sender, queueId);
        }
    }

    internal async Task SubmitAsync(string sender, string recipient, string reason, string queueId, int attempts,
        DeliveryNotificationKind kind, (long Id, int Claim)? claim, CancellationToken cancellationToken, string? dsnOptions = null)
    {
        var hostName = configuration["Worker:HostName"] ?? configuration["Smtp:HostName"] ?? "mail.localhost";
        if (kind == DeliveryNotificationKind.Vacation)
        {
            using var reply = new MimeMessage
            {
                Subject = "自动回复", MessageId = MimeUtils.GenerateMessageId(hostName), Date = DateTimeOffset.UtcNow,
                From = { MailboxAddress.Parse(recipient) }, To = { MailboxAddress.Parse(sender) },
                Body = new TextPart("plain") { Text = reason }
            };
            reply.Headers.Add("Auto-Submitted", "auto-replied");
            await using var bodyStream = new MemoryStream();
            await reply.WriteToAsync(bodyStream, cancellationToken);
            bodyStream.Position = 0;
            await inbound.AcceptAsync(new InboundEnvelope("", [sender], "system", "local", hostName)
                { SourceType = "vacation", BounceClaim = claim }, bodyStream, cancellationToken);
            return;
        }
        var templates = await settings.GetMessageTemplateSettingsAsync(cancellationToken);
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["recipient"] = recipient, ["reason"] = reason, ["queueId"] = queueId,
            ["attempts"] = attempts.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var (subject, body) = kind switch
        {
            DeliveryNotificationKind.Delivered => ("邮件已投递", "<p>{recipient} 已收到邮件。</p>"),
            DeliveryNotificationKind.Relayed => ("邮件已中继", "<p>下一跳已接收发往 {recipient} 的邮件。</p>"),
            DeliveryNotificationKind.Delayed => ("邮件投递延迟", "<p>将继续尝试投递到 {recipient}。</p>"),
            DeliveryNotificationKind.QuotaExceeded => (templates.QuotaExceededSubject!, templates.QuotaExceededBody!),
            DeliveryNotificationKind.PermanentFailure => (templates.PermanentFailureSubject, templates.PermanentFailureBody),
            _ => (templates.RetryExhaustedSubject, templates.RetryExhaustedBody)
        };
        var html = SystemSettingsService.RenderHtmlTemplate(body, variables);
        using var message = new MimeMessage
        {
            Sender = new MailboxAddress(templates.SenderDisplayName, $"postmaster@{hostName}"),
            From = { new MailboxAddress(templates.SenderDisplayName, $"postmaster@{hostName}") },
            To = { MailboxAddress.Parse(sender) },
            Subject = SystemSettingsService.RenderTemplate(subject, variables),
            MessageId = MimeUtils.GenerateMessageId(hostName), Date = DateTimeOffset.UtcNow,
            Body = new BodyBuilder { TextBody = SystemSettingsService.HtmlToPlainText(html), HtmlBody = html }.ToMessageBody()
        };
        var request = DsnRequest.Read(dsnOptions);
        var report = request.Report(message.Body, hostName, recipient, kind);
        if (request.ContentKey is { } key && contentStore != null && kind is not
            (DeliveryNotificationKind.Delivered or DeliveryNotificationKind.Relayed))
        {
            try
            {
                await using var original = await contentStore.OpenReadAsync(key, cancellationToken);
                if (request.Return == "FULL")
                    report.Add(new MessagePart { Message = await MimeMessage.LoadAsync(original, cancellationToken) });
                else
                {
                    var headers = await HeaderList.LoadAsync(original, cancellationToken);
                    using var bytes = new MemoryStream();
                    await headers.WriteToAsync(bytes, cancellationToken);
                    report.Add(new TextPart("rfc822-headers") { Text = System.Text.Encoding.UTF8.GetString(bytes.ToArray()) });
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or FormatException)
            {
                logger.LogWarning(ex, "Original message unavailable for DSN {QueueId}.", queueId);
            }
        }
        message.Body = report;
        message.Headers.Add("Auto-Submitted", "auto-replied");
        await using var memory = new MemoryStream();
        await message.WriteToAsync(memory, cancellationToken);
        memory.Position = 0;
        await inbound.AcceptAsync(new InboundEnvelope(string.Empty, [sender], "system", "local", hostName)
            { SourceType = "bounce", BounceClaim = claim },
            memory, cancellationToken);
    }
}
