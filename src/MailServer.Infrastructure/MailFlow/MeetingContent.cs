using System.Globalization;
using System.Text;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using MimeKit;
using MimeKit.Utils;
using Calendar = Ical.Net.Calendar;

namespace MailServer.Infrastructure;

public sealed record MeetingData(string Uid, string Organizer, int Sequence, string Method, string Title,
    string Location, string Description, string Start, string End, string Zone, bool AllDay,
    Dictionary<string, string> Guests, string Instance = "", string Rule = "", bool Cancelled = false, string StampUtc = "");
public sealed record ContactData(string Name, string[] Emails, string[] Phones);

public static class MeetingContent
{
    private static string Address(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "mailto" } &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        MailboxAddress.TryParse(Uri.UnescapeDataString(uri.OriginalString[7..]), out var email) ? email.Address : "";

    private static string Stamp(CalDateTime? value) => value switch
    {
        null => "",
        { HasTime: false } => value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        { IsFloating: true } => value.Value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
        _ => value.AsUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
    };

    public static MeetingData? Parse(string text, string? method = null)
    {
        if (text.Length is 0 or > 262144 || !text.Contains("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase)) return null;
        // Bound nesting before invoking a recursive component parser. Do not expand recurrence rules on receipt.
        if (System.Text.RegularExpressions.Regex.Count(text, "(?i)BEGIN:") > 128) return null;
        try
        {
            var calendar = Calendar.Load(text);
            if (calendar?.Events.Count != 1) return null;
            var e = calendar.Events.First();
            if (string.IsNullOrWhiteSpace(e.Uid) || e.Uid.Length > 255 || e.Attendees.Count > 256) return null;
            if (method != null && calendar.Method != null &&
                !method.Equals(calendar.Method, StringComparison.OrdinalIgnoreCase)) return null;
            var verb = (calendar.Method ?? method ?? "PUBLISH").ToUpperInvariant();
            var guests = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var guest in e.Attendees)
                if (Address(guest.Value) is { Length: > 0 } address)
                    guests[address] = guest.ParticipationStatus ?? "NEEDS-ACTION";
            return new(e.Uid, Address(e.Organizer?.Value), e.Sequence, verb, e.Summary ?? "", e.Location ?? "",
                e.Description ?? "", Stamp(e.DtStart), Stamp(e.DtEnd), e.DtStart?.TzId ?? "",
                e.DtStart is { HasTime: false }, guests, Stamp(e.RecurrenceIdentifier?.StartTime),
                e.RecurrenceRule?.ToString() ?? "", verb == "CANCEL" || e.Status == "CANCELLED", Stamp(e.DtStamp));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    public static (MeetingData? Meeting, List<ContactData> Cards) Read(MimeMessage message)
    {
        MeetingData? meeting = null;
        var cards = new List<ContactData>();
        var remaining = 1024 * 1024;
        foreach (var part in message.BodyParts.OfType<MimePart>().Take(128))
        {
            var type = part.ContentType.MimeType.ToLowerInvariant();
            var ext = Path.GetExtension(part.FileName)?.ToLowerInvariant();
            var calendar = type == "text/calendar" || ext == ".ics";
            if (!calendar && type is not ("text/vcard" or "text/x-vcard") && ext != ".vcf") continue;
            if (part.Content is null || remaining <= 0) break;
            try
            {
                using var stream = part.Content.Open();
                var buffer = new byte[Math.Min(remaining, 262145)];
                var count = stream.ReadAtLeast(buffer, buffer.Length, false);
                remaining -= count;
                if (count == buffer.Length) continue;
                var text = Encoding.UTF8.GetString(buffer, 0, count).TrimStart('\uFEFF');
                if (calendar) meeting ??= Parse(text, part.ContentType.Parameters["method"]);
                else if (cards.Count < 32 && ParseCard(text) is { } card) cards.Add(card);
            }
            catch (Exception ex) when (ex is FormatException or IOException or ArgumentException) { }
        }
        return (meeting, cards);
    }

    private static ContactData? ParseCard(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace("\n ", "").Replace("\n\t", "").Trim().Split('\n');
        if (!lines[0].Equals("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase) ||
            !lines[^1].Equals("END:VCARD", StringComparison.OrdinalIgnoreCase)) return null;
        var emails = new List<string>();
        var phones = new List<string>();
        string name = "";
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':');
            if (colon < 1 || line.Length > 2048) continue;
            var key = line[..colon].Split(';')[0].Split('.')[^1].ToUpperInvariant();
            var value = line[(colon + 1)..].Replace("\\,", ",").Replace("\\;", ";").Trim();
            if (key == "FN") name = value;
            if (key == "TEL" && phones.Count < 32) phones.Add(value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ? value[4..] : value);
            if (key == "EMAIL" && emails.Count < 32) emails.Add(value);
        }
        return name.Length == 0 ? null : new(name, emails.ToArray(), phones.ToArray());
    }

    internal static CalDateTime Date(string value)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return new CalDateTime(day);
        if (!DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
            throw new ArgumentException("Use a UTC timestamp or calendar date.");
        return new CalDateTime(utc, "UTC", true);
    }

    internal static MimeMessage Compose(MeetingData data, string sender, string[] recipients)
    {
        var calendar = new Calendar { Method = data.Method, Version = "2.0", ProductId = "-//MailServer//Meetings//EN" };
        var item = new CalendarEvent
        {
            Uid = data.Uid, Sequence = data.Sequence, DtStamp = CalDateTime.UtcNow,
            Organizer = new Organizer("mailto:" + data.Organizer), Summary = data.Title,
            Description = data.Description, Location = data.Location, DtStart = Date(data.Start), DtEnd = Date(data.End)
        };
        if (data.Instance.Length != 0) item.RecurrenceIdentifier = new RecurrenceIdentifier(Date(data.Instance), null);
        if (data.Method == "CANCEL") item.Status = "CANCELLED";
        if (data.Rule.Length > 0 && data.Method == "REQUEST") item.RecurrenceRule = new RecurrenceRule(data.Rule);
        foreach (var (email, status) in data.Guests)
            item.Attendees.Add(new Attendee("mailto:" + email) { ParticipationStatus = status, Rsvp = data.Method == "REQUEST" });
        calendar.Events.Add(item);
        var invite = new TextPart("calendar") { Text = new CalendarSerializer().SerializeToString(calendar) ?? throw new FormatException() };
        invite.ContentType.Parameters["method"] = data.Method;
        var message = new MimeMessage
        {
            Subject = $"{data.Method}: {data.Title}", Date = DateTimeOffset.UtcNow, MessageId = MimeUtils.GenerateMessageId(),
            Body = new Multipart("alternative")
            {
                new TextPart("plain") { Text = $"{data.Title}\n{data.Start} – {data.End}\n{data.Location}\n{data.Description}" }, invite
            }
        };
        message.From.Add(MailboxAddress.Parse(sender));
        foreach (var address in recipients) message.To.Add(MailboxAddress.Parse(address));
        return message;
    }
}
