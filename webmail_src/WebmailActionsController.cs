using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MailServer.Webmail.V1;
using Microsoft.AspNetCore.Mvc;

namespace Webmail.Gateway;

public sealed partial class WebmailController
{
    private static readonly JsonFormatter Output = new(new JsonFormatter.Settings(true));

    [HttpPost("/api/webmail/actions/send")]
    [RequestSizeLimit(16 * 1024 * 1024)]
    public Task<IActionResult> Send([FromBody] JsonElement data, CancellationToken token) =>
        ExecuteAsync("send", data, token);

    [HttpPost("/api/webmail/actions/{operation}")]
    [RequestSizeLimit(128 * 1024)]
    public Task<IActionResult> Act(string operation, [FromBody] JsonElement data, CancellationToken token) =>
        ExecuteAsync(operation, data, token);

    private async Task<IActionResult> ExecuteAsync(string operation, JsonElement data, CancellationToken token)
    {
        if (sessions.Read(HttpContext) is not { } session) return RequireLogin();
        if (!await antiforgery.IsRequestValidAsync(HttpContext)) return Failure(400, "页面已过期，请刷新。");
        if (data.ValueKind != JsonValueKind.Object) return Failure(400, "缺少请求内容。");
        T Read<T>() where T : IMessage<T>, new() => JsonParser.Default.Parse<T>(data.GetRawText());
        var options = session.Call(token, timeoutSeconds: 60);
        try
        {
            IMessage? response = operation switch
            {
                "send" => await client.SubmitMailAsync(Read<ComposeMail>(), options),
                "folder-delete" => await client.DeleteFolderAsync(Read<DeleteFolderRequest>(), options),
                "folder" => await client.CreateFolderAsync(Read<NewFolder>(), options),
                "change" => await client.UpdateMailAsync(Read<MailChange>(), options),
                "meeting-get" => await client.GetMeetingAsync(Read<MeetingKey>(), options),
                "meeting-save" => await client.SaveMeetingAsync(Read<SaveMeetingRequest>(), options),
                "meeting-reply" => await client.ReplyMeetingAsync(Read<ReplyMeetingRequest>(), options),
                "meeting-remind" => await client.RemindMeetingAsync(Read<RemindMeetingRequest>(), options),
                "meeting-cancel" => await client.CancelMeetingAsync(Read<CancelMeetingRequest>(), options),
                "settings-get" => await client.GetMailPreferencesAsync(new Empty(), options),
                "settings-save" => await client.SaveMailPreferencesAsync(Read<MailPreferenceSettings>(), options),
                "receipt" => await client.SendReadReceiptAsync(Read<MessageConsent>(), options),
                "unsubscribe" => await client.UnsubscribeAsync(Read<MessageConsent>(), options),
                _ => null
            };
            return response == null ? NotFound() : Content(Output.Format(response), "application/json");
        }
        catch (RpcException e) { return RpcFailure(e); }
        catch (Exception e) when (e is InvalidProtocolBufferException or InvalidJsonException or FormatException or OverflowException)
        { return Failure(400, "请求内容格式错误。"); }
    }
}
