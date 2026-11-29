using System.Globalization;
using System.Text;
using Grpc.Core;
using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.PluginSdk;
using MailServer.PluginSdk.Smtp;
using MailServer.Smtp;
using MailServer.Webmail.V1;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Utils;

namespace MailServer.Api;

internal sealed class WebmailSubmission(
    IInboundMessageService inbound,
    MailRuleService rules,
    ISmtpSenderAuthorizer senderAuthorizer,
    IMimeInspectionService mimeInspection,
    IServiceScopeFactory scopeFactory,
    IOptions<SmtpServerOptions> smtpOptions,
    IOptions<StorageOptions> storageOptions,
    SnowflakeGenerator ids,
    ILogger<WebmailSubmission> logger)
{
    private const long AttachmentLimit = 25L * 1024 * 1024;
    private const int AttachmentCount = 10;
    private const int BodyLimit = 256 * 1024;
    private readonly SemaphoreSlim _slots = new(8);

    public async Task<SubmissionResult> SubmitAsync(Guid accountId, string sender,
        IAsyncStreamReader<SubmissionFrame> frames, HttpContext context, CancellationToken token)
    {
        if (!await _slots.WaitAsync(0, token))
            throw Error(StatusCode.ResourceExhausted, "DATA", "451 4.3.2 Submission service is busy");
        try
        {
            return await SubmitCoreAsync(accountId, sender, frames, context, token);
        }
        catch (Exception error) when (error is MailboxQuotaExceededException or DomainQuotaExceededException)
        {
            logger.LogInformation(error, "Webmail submission exceeded a recipient quota for account {AccountId}.", accountId);
            throw Error(StatusCode.FailedPrecondition, "DATA", "552 5.2.2 Recipient mailbox storage quota exceeded");
        }
        catch (Exception error) when (DatabaseFailurePolicy.IsConcurrencyConflict(error))
        {
            logger.LogWarning(error, "Webmail submission encountered a storage conflict for account {AccountId}.", accountId);
            throw Error(StatusCode.Unavailable, "DATA", "451 4.3.0 Temporary storage concurrency conflict");
        }
        catch (Exception error) when (error is InvalidDataException)
        {
            logger.LogWarning(error, "Webmail submission exceeded a storage or message limit for account {AccountId}.", accountId);
            throw Error(StatusCode.ResourceExhausted, "DATA", "552 5.3.4 Message exceeds the storage limit");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogError(error, "Webmail submission could not access temporary or permanent storage for account {AccountId}.", accountId);
            throw Error(StatusCode.Unavailable, "DATA", "451 4.3.0 Temporary storage failure");
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<SubmissionResult> SubmitCoreAsync(Guid accountId, string sender,
        IAsyncStreamReader<SubmissionFrame> frames, HttpContext context, CancellationToken token)
    {
        if (!await frames.MoveNext(token) || frames.Current.Headers is not { } headers ||
            headers.Subject.Length > 998 || headers.Subject.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(headers.TextBody) > BodyLimit || headers.TextBody.Contains('\0'))
            throw Error(StatusCode.InvalidArgument, "DATA", "554 5.6.0 Invalid message headers or body");

        var traceId = ids.NextId();
        using var message = new MimeMessage
        {
            Subject = headers.Subject,
            Date = DateTimeOffset.UtcNow,
            MessageId = $"{traceId}@{sender[(sender.LastIndexOf('@') + 1)..]}"
        };
        message.From.Add(MailboxAddress.Parse(sender));
        var to = ParseRecipients(headers.To);
        var cc = ParseRecipients(headers.Cc);
        var bcc = ParseRecipients(headers.Bcc);
        var recipients = to.Concat(cc).Concat(bcc).Select(address => address.Address)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (recipients.Length == 0)
            throw Error(StatusCode.InvalidArgument, "RCPT TO", "501 5.1.3 At least one recipient is required");
        if (to.Count + cc.Count + bcc.Count > Math.Min(100, smtpOptions.Value.MaximumRecipients))
            throw Error(StatusCode.InvalidArgument, "RCPT TO", "452 4.5.3 Too many recipients");
        message.To.AddRange(to);
        message.Cc.AddRange(cc);
        if (!await senderAuthorizer.IsAuthorizedSenderAsync(accountId, sender, token))
            throw Error(StatusCode.PermissionDenied, "MAIL FROM", "553 5.7.1 Sender address is not authorized");

        var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        const string helo = "webmail";
        await using var scope = scopeFactory.CreateAsyncScope();
        var pipeline = scope.ServiceProvider.GetService<PluginPipeline>();
        if (pipeline is not null)
        {
            CheckPolicy(await pipeline.OnSmtpSenderAsync(new SmtpSenderContext(sender, remote, sender, accountId), token),
                "MAIL FROM", "451 4.7.1", "550 5.7.1", "Sender");
            var acceptedRecipients = new List<string>();
            foreach (var recipient in recipients)
            {
                CheckPolicy(await pipeline.OnSmtpRecipientAsync(
                    new SmtpRecipientContext(sender, recipient, acceptedRecipients, remote, sender, accountId), token),
                    "RCPT TO", "451 4.7.1", "550 5.7.1", recipient);
                acceptedRecipients.Add(recipient);
            }
        }

        var text = new TextPart("plain") { Text = headers.TextBody, ContentTransferEncoding = ContentEncoding.QuotedPrintable };
        var mixed = new Multipart("mixed") { text };
        message.Body = mixed;
        await ReadAttachmentsAsync(mixed, frames, token);
        if (mixed.Count == 1)
        {
            mixed.RemoveAt(0);
            message.Body = text;
            mixed.Dispose();
        }

        await using var content = TemporaryFile();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        await message.WriteToAsync(format, content, token);
        if (content.Length > Math.Min(smtpOptions.Value.MaximumMessageBytes, storageOptions.Value.MaximumMessageBytes))
            throw Error(StatusCode.ResourceExhausted, "DATA", "552 5.3.4 Message size exceeds fixed maximum");

        using var ruleEvaluation = MailRuleService.BeginEvaluationScope();
        var facts = MailRuleService.BuildFacts(message, sender, recipients, content.Length, DateTimeOffset.UtcNow);
        MailRuleRejection? rejection;
        try
        {
            rejection = await rules.EvaluateOutgoingRejectionAsync(accountId, facts, token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(error, "Outgoing rule evaluation failed for Webmail account {AccountId}.", accountId);
            throw Error(StatusCode.Unavailable, "DATA", "451 4.3.0 Mail policy is temporarily unavailable");
        }
        if (rejection is not null)
            throw Error(StatusCode.FailedPrecondition, "DATA", string.IsNullOrWhiteSpace(rejection.Reason)
                ? "550 5.7.1 Message rejected by outgoing rule"
                : $"550 5.7.1 {rejection.Reason}");

        if (pipeline is not null)
        {
            content.Position = 0;
            CheckPolicy(await pipeline.OnMessageContentAsync(sender, recipients, "7BIT", content, token),
                "DATA", "451 4.6.0", "554 5.6.0", "Message content");
            CheckPolicy(await pipeline.OnSmtpSessionAsync(
                new SmtpSessionContext(remote, helo, sender, context.Request.IsHttps), token),
                "DATA", "451 4.7.1", "550 5.7.1", "Submission session");

            var policy = await pipeline.OnMessageWithSourceAsync(
                new MessageAcceptanceContext(sender, recipients, "pending", content.Length, remote), token);
            if (policy.Decision.Kind == PluginDecisionKind.Quarantine)
            {
                content.Position = 0;
                await scope.ServiceProvider.GetRequiredService<IQuarantineService>().CreateAsync(
                    new QuarantineCreateRequest(sender, recipients, remote, content,
                        policy.PluginId, policy.PluginName, policy.Decision.Message), token);
                return new SubmissionResult { Quarantined = true, Response = "250 2.6.0 Message quarantined for review" };
            }
            CheckPolicy(policy.Decision, "DATA", "451 4.7.1", "550 5.7.1", "Message");
        }

        content.Position = 0;
        if (!await senderAuthorizer.IsAuthorizedSenderAsync(accountId, sender, token))
            throw Error(StatusCode.PermissionDenied, "MAIL FROM", "553 5.7.1 Sender address is not authorized");
        InboundAcceptance result;
        try
        {
            result = await inbound.AcceptAsync(new InboundEnvelope(sender, recipients, sender, remote, helo, accountId, traceId),
                content, token);
        }
        catch (InvalidOperationException error)
        {
            logger.LogWarning(error, "Webmail submission was rejected for account {AccountId}.", accountId);
            throw Error(StatusCode.FailedPrecondition, "DATA", "554 5.3.0 Message could not be accepted");
        }

        // The message has already been accepted. A notification failure cannot make it safe to retry submission.
        if (pipeline is not null)
        {
            try
            {
                await pipeline.OnMessageAcceptedAsync(new MessageAcceptedContext(
                    result.MessageId, sender, recipients, remote, sender), token);
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "Post-acceptance plugin failed for Webmail message {MessageId}.", result.MessageId);
            }
        }

        return new SubmissionResult
        {
            MessageId = result.MessageId.ToString("D"),
            LocalDeliveries = result.LocalDeliveries,
            QueuedDeliveries = result.QueuedDeliveries,
            Response = string.Create(CultureInfo.InvariantCulture, $"250 2.0.0 Queued as {result.MessageId}")
        };
    }

    private async Task ReadAttachmentsAsync(Multipart body, IAsyncStreamReader<SubmissionFrame> frames, CancellationToken token)
    {
        long remainingBudget = AttachmentLimit;
        while (await frames.MoveNext(token))
        {
            var file = frames.Current.File;
            if (file is null || file.Name.Length is 0 or > 255 || file.Name.Any(char.IsControl) || file.Size < 0)
                throw Error(StatusCode.InvalidArgument, "DATA", "554 5.6.0 Invalid attachment descriptor");
            if (body.Count > AttachmentCount || file.Size > remainingBudget)
                throw Error(StatusCode.ResourceExhausted, "DATA", "552 5.3.4 Attachment limit exceeded");

            var name = mimeInspection.SanitizeFileName(file.Name);
            var stream = TemporaryFile();
            try
            {
                var remaining = file.Size;
                while (remaining > 0)
                {
                    if (!await frames.MoveNext(token) || frames.Current.PayloadCase != SubmissionFrame.PayloadOneofCase.Data ||
                        frames.Current.Data.Length is 0 or > 65536 || frames.Current.Data.Length > remaining)
                        throw Error(StatusCode.InvalidArgument, "DATA", "554 5.6.0 Incomplete or invalid attachment data");
                    var data = frames.Current.Data.Memory;
                    await stream.WriteAsync(data, token);
                    remaining -= data.Length;
                }
                stream.Position = 0;
                body.Add(new MimePart("application", "octet-stream")
                {
                    Content = new MimeContent(stream),
                    ContentTransferEncoding = ContentEncoding.Base64,
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                    FileName = string.IsNullOrWhiteSpace(name) ? "attachment" : name
                });
                remainingBudget -= file.Size;
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
        }
    }

    private static List<MailboxAddress> ParseRecipients(IEnumerable<string> input)
    {
        var parsed = new List<MailboxAddress>();
        foreach (var value in input)
        {
            if (value.Length is 0 or > 320 || value.Any(char.IsControl) ||
                !MailboxAddress.TryParse(value, out var address) || !address.Address.Contains('@'))
                throw Error(StatusCode.InvalidArgument, "RCPT TO", "501 5.1.3 Invalid recipient address");
            parsed.Add(address);
        }
        return parsed;
    }

    private static FileStream TemporaryFile()
    {
        var windows = OperatingSystem.IsWindows();
        var path = Path.Combine(Path.GetTempPath(), "webmail-" + Path.GetRandomFileName());
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous | (windows ? FileOptions.DeleteOnClose : FileOptions.None)
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(path, options);
        if (windows) return stream;
        try
        {
            // The open Unix handle survives unlinking, including if the process is killed.
            File.Delete(path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void CheckPolicy(PluginDecision decision, string stage, string temporary, string permanent, string subject)
    {
        if (decision.Kind == PluginDecisionKind.Continue) return;
        var defer = decision.Kind == PluginDecisionKind.Defer;
        throw Error(defer ? StatusCode.Unavailable : StatusCode.FailedPrecondition, stage,
            $"{(defer ? temporary : permanent)} {subject}: {decision.Message ?? (defer ? "Deferred by policy" : "Rejected by policy")}");
    }

    private static RpcException Error(StatusCode code, string stage, string response) => new(
        new Status(code, "SMTP submission rejected."),
        new Metadata
        {
            { "webmail-stage", stage },
            { "webmail-response-bin", Encoding.UTF8.GetBytes(WebmailMailbox.Limit(response, 2000)) }
        });
}
