using System.Buffers;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using MailServer.Webmail.V1;
using Microsoft.AspNetCore.Mvc;
using RpcCode = Grpc.Core.StatusCode;

namespace Webmail.Gateway;

public sealed partial class WebmailController
{
    private const int AttachmentBytes = 25 * 1024 * 1024;
    private const int UploadRequestBytes = AttachmentBytes + 2 * 1024 * 1024;
    private static readonly SemaphoreSlim UploadSlots = new(8);
    private static readonly JsonSerializerOptions ComposeJson = new(JsonSerializerDefaults.Web);

    [HttpGet("/api/webmail/contacts")]
    public async Task<IActionResult> Contacts([FromQuery] string? query, [FromQuery] int offset, CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (!ModelState.IsValid || query?.Length > 200 || offset is < 0 or > 10_000)
            return Failure(400, "通讯录搜索参数无效。");
        try
        {
            var result = await client.SearchContactsAsync(new ContactSearchRequest { Query = query ?? "", Offset = offset }, session.Call(token));
            return Ok(new { addresses = result.Contacts.Select(contact => contact.Address), result.HasMore });
        }
        catch (RpcException error) { return RpcFailure(error); }
    }

    [HttpPost("/api/webmail/submissions")]
    [RequestSizeLimit(UploadRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = AttachmentBytes, MemoryBufferThreshold = 1,
        ValueLengthLimit = 2 * 1024 * 1024, ValueCountLimit = 16)]
    public async Task<IActionResult> Submit(CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (!Request.Headers.ContainsKey("X-Webmail-CSRF") || !await antiforgery.IsRequestValidAsync(HttpContext))
            return Failure(400, "页面验证已过期，请刷新后重试。");
        if (Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
            return Failure(415, "请使用表单上传邮件。");
        if (!await UploadSlots.WaitAsync(0, token))
            return Failure(429, "邮件上传服务当前繁忙，请稍后重试。");

        try
        {
            var form = await Request.ReadFormAsync(token);
            if (form.Files.Count > 10 || form.Files.Sum(file => file.Length) > AttachmentBytes)
                return Failure(413, "最多上传 10 个附件，总大小不得超过 25 MiB。");
            if (form["message"].Count != 1)
                return Failure(400, "缺少邮件内容。");
            var input = JsonSerializer.Deserialize<ComposeInput>(form["message"].ToString(), ComposeJson);
            if (input is null || !TryComposeHeaders(input, out var headers))
                return Failure(400, "请检查收件人、主题和正文长度。");

            using var call = client.SubmitMessage(session.Call(token, timeoutSeconds: 300));
            try
            {
                await call.RequestStream.WriteAsync(new SubmissionFrame { Headers = headers }, token);
                await UploadFilesAsync(form.Files, call.RequestStream, token);
                await call.RequestStream.CompleteAsync();
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is InvalidOperationException or RpcException or OperationCanceledException)
            {
                // The server can reject the envelope before reading the remaining upload.
                return SubmissionResponse(await call.ResponseAsync);
            }
            return SubmissionResponse(await call.ResponseAsync);
        }
        catch (BadHttpRequestException error) when (error.StatusCode == 413)
        {
            return Failure(413, "邮件和附件超出了上传大小限制。");
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            return Failure(400, "上传内容无效或超出限制。");
        }
        catch (RpcException error) { return RpcFailure(error, "SMTP", "SUBMIT"); }
        catch (IOException error) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(error, "Webmail could not read a temporary upload.");
            return Failure(503, "暂时无法读取上传附件。");
        }
        finally
        {
            UploadSlots.Release();
        }
    }

    private IActionResult SubmissionResponse(SubmissionResult result) => Ok(new
    {
        messageId = result.MessageId.Length > 0 ? result.MessageId : null,
        result.LocalDeliveries, result.QueuedDeliveries, result.Response, result.Quarantined
    });

    private static bool TryComposeHeaders(ComposeInput input, out SubmissionHeaders headers)
    {
        headers = new() { Subject = input.Subject ?? "", TextBody = input.TextBody ?? "" };
        var recipients = new[] { input.To ?? [], input.Cc ?? [], input.Bcc ?? [] };
        if (headers.Subject.Length > 998 || Encoding.UTF8.GetByteCount(headers.TextBody) > 256 * 1024 ||
            recipients.Sum(group => group.Length) is < 1 or > 100 ||
            recipients.SelectMany(group => group).Any(address => string.IsNullOrWhiteSpace(address) || address.Length > 320))
            return false;
        headers.To.AddRange(recipients[0]);
        headers.Cc.AddRange(recipients[1]);
        headers.Bcc.AddRange(recipients[2]);
        return true;
    }

    private static async Task UploadFilesAsync(IFormFileCollection files, IClientStreamWriter<SubmissionFrame> request, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            foreach (var file in files)
            {
                var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
                await request.WriteAsync(new SubmissionFrame { File = new SubmissionFile { Name = name, Size = file.Length } }, token);
                await using var source = file.OpenReadStream();
                while (await source.ReadAsync(buffer.AsMemory(0, 64 * 1024), token) is var length && length > 0)
                    await request.WriteAsync(new SubmissionFrame { Data = ByteString.CopyFrom(buffer, 0, length) }, token);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private sealed record ComposeInput(string[]? To, string[]? Cc, string[]? Bcc, string? Subject, string? TextBody);
}
