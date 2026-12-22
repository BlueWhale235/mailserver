using System.Text.Json;
using MimeKit;

namespace MailServer.Infrastructure;

internal sealed record DsnRequest(string? EnvelopeId, string? Return, string? Original, string? Notify,
    string? ContentKey = null, string? Status = null)
{
    internal bool Wants(string eventName) => Notify is null ? eventName == "FAILURE" :
        Notify.Split(',').Contains(eventName, StringComparer.OrdinalIgnoreCase);
    internal string Encode() => JsonSerializer.Serialize(this);
    internal static DsnRequest Read(string? value) => value is null ? new(null, null, null, null)
        : JsonSerializer.Deserialize<DsnRequest>(value)!;

    internal static bool ValidNotify(string value)
    {
        if (value == "NEVER") return true;
        var items = value.Split(',');
        return items.Length is >= 1 and <= 3 && items.Distinct().Count() == items.Length &&
            items.All(x => x is "SUCCESS" or "DELAY" or "FAILURE");
    }

    internal MultipartReport Report(MimeEntity explanation, string host, string recipient, DeliveryNotificationKind kind)
    {
        var (action, code) = kind switch
        {
            DeliveryNotificationKind.Delivered => ("delivered", "2.0.0"),
            DeliveryNotificationKind.Relayed => ("relayed", "2.0.0"),
            DeliveryNotificationKind.Delayed => ("delayed", "4.0.0"),
            DeliveryNotificationKind.QuotaExceeded => ("failed", "5.2.2"),
            DeliveryNotificationKind.RetryExhausted => ("failed", "5.4.7"),
            _ => ("failed", "5.0.0")
        };
        var status = new MessageDeliveryStatus();
        var message = new HeaderList { { "Reporting-MTA", "dns; " + host } };
        if (EnvelopeId != null) message.Add("Original-Envelope-Id", EnvelopeId);
        var result = new HeaderList();
        if (Original != null) result.Add("Original-Recipient", Original);
        result.Add("Final-Recipient", "rfc822; " + recipient);
        result.Add("Action", action);
        result.Add("Status", Status?.StartsWith(code[..2], StringComparison.Ordinal) == true ? Status : code);
        status.StatusGroups.Add(message);
        status.StatusGroups.Add(result);
        return new MultipartReport("delivery-status", explanation, status);
    }
}
