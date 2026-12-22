using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MailServer.Infrastructure;

public sealed record IncomingRule(string Name, string Field, string Op, string[] Values, string Folder, bool Enabled)
{
    internal void Validate()
    {
        if (Name is null || Name.Any(char.IsControl) || Field is not ("From" or "To" or "Cc" or "Subject") ||
            Op is not ("contains" or "is") || Values is not { Length: > 0 } ||
            Values.Any(v => string.IsNullOrWhiteSpace(v) || v.Any(char.IsControl)) ||
            string.IsNullOrWhiteSpace(Folder) || Folder.Length > 255 || Folder.Any(char.IsControl))
            throw new FormatException("Invalid incoming rule.");
    }

    internal bool Matches(MimeMessage mail) => Enabled && mail.Headers.Any(h =>
        h.Field.Equals(Field, StringComparison.OrdinalIgnoreCase) && Values.Any(value =>
            Op == "is" ? h.Value.Equals(value, StringComparison.OrdinalIgnoreCase)
                       : h.Value.Contains(value, StringComparison.OrdinalIgnoreCase)));
}

public sealed record MailPreferences(IncomingRule[] Rules, string AwayText, DateTimeOffset? Starts, DateTimeOffset? Ends, int Days = 7, bool Disabled = false, bool Always = false, string? LegacyBackup = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public long Revision { get; init; }

    private const string Kind = "mail-preferences";
    internal string? Destination(MimeMessage mail) => Rules.FirstOrDefault(rule => rule.Matches(mail))?.Folder;

    // Import only records produced by the old form. Other text stays inert for manual recovery.
    internal static MailPreferences Decode(string payload)
    {
        var settings = JsonSerializer.Deserialize<MailPreferences>(payload) ?? throw new FormatException();
        if (settings.Rules != null) return settings;
        using var json = JsonDocument.Parse(payload);
        var old = json.RootElement.GetProperty("Script").GetString() ?? "";
        var lines = old.ReplaceLineEndings("\n").Split('\n');
        int start = Array.IndexOf(lines, "# Webmail rules v1");
        int end = Array.IndexOf(lines, "# End Webmail rules");
        var rules = new List<IncomingRule>();
        var fallback = settings with { Rules = [], LegacyBackup = string.IsNullOrWhiteSpace(old) ? null : old };
        if (start < 0 || end <= start || (end - start) % 2 == 0) return fallback;
        for (int i = start + 1; i < end; i += 2)
        {
            var match = Regex.Match(lines[i+1], """^(# )?if header :(contains|is) "(From|To|Cc|Subject)" "([^"]+)" \{ fileinto "([^"]+)"; stop; \}$""",
                RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            if (!match.Success) return fallback;
            var g = match.Groups;
            var rule = new IncomingRule("", g[3].Value, g[2].Value, [g[4].Value], g[5].Value, !g[1].Success);
            if (lines[i].StartsWith("# name: ", StringComparison.Ordinal))
                rules.Add(rule with { Name = lines[i][8..] });
            else if (lines[i] == "# or" && rules.Count > 0 && (rule with { Name = rules[^1].Name, Values = rules[^1].Values }) == rules[^1])
                rules[^1] = rules[^1] with { Values = [..rules[^1].Values, ..rule.Values] };
            else return fallback;
        }
        var custom = lines.Take(start).Concat(lines.Skip(end+1)).Any(l => l.Trim() is not ("" or "require \"fileinto\";"));
        return settings with { Rules = rules.ToArray(), LegacyBackup = custom ? old : null };
    }

    public static async Task<MailPreferences> ReadAsync(MailDbContext db, long id, CancellationToken token)
    {
        var row = await db.MailInteractions.FindAsync([MailInteraction.KeyFor(id, Kind, "")], token);
        return row is null ? new([], "", null, null) : Decode(row.Payload) with { Revision = row.Version };
    }

    internal static async Task<Dictionary<long, MailPreferences>> ReadManyAsync(
        MailDbContext db, IEnumerable<long> accountIds, CancellationToken token)
    {
        using var stage = PerformanceTelemetry.Stage("mailbox.preferences");
        var result = new Dictionary<long, MailPreferences>();
        foreach (var batch in accountIds.Distinct().Chunk(256))
        {
            var keys = batch.Select(id => MailInteraction.KeyFor(id, Kind, "")).ToArray();
            var rows = await db.MailInteractions.AsNoTracking().WhereAny(keys, key => x => x.Key == key)
                .Select(x => new { x.AccountId, x.Payload, x.Version }).ToListAsync(token);
            foreach (var row in rows)
                result.Add(row.AccountId, Decode(row.Payload) with { Revision = row.Version });
        }
        return result;
    }

    public async Task SaveAsync(MailDbContext db, long id, CancellationToken token, long? expectedRevision = null)
    {
        foreach (var rule in Rules) rule.Validate();
        if (JsonSerializer.Serialize(Rules, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Length > 32768)
            throw new FormatException("Too many rules.");
        if (AwayText.Length > 4096 || Days is < 1 or > 90 || !Disabled && !Always && AwayText.Length > 0 &&
            (Starts == null || Ends == null || Starts >= Ends)) throw new FormatException("Invalid vacation settings.");
        var row = await db.MailInteractions.FindAsync([MailInteraction.KeyFor(id, Kind, "")], token);
        if (expectedRevision.HasValue && expectedRevision != (row?.Version ?? 0))
            throw new DbUpdateConcurrencyException("Mail preferences changed.");
        var saved = this with { LegacyBackup = row == null ? null : Decode(row.Payload).LegacyBackup };
        await MailInteraction.ApplyAsync(db, new(id, Kind, "", row?.Version ?? 0, JsonSerializer.Serialize(saved)), token);
        await db.SaveChangesAsync(token);
    }

    internal async Task QueueVacationAsync(MailDbContext db, MailAccount account, InboundEnvelope envelope,
        MimeMessage message, DateTimeOffset now, CancellationToken token)
    {
        if (Disabled || AwayText.Length == 0 || (!Always && (Starts == null || Ends == null || now < Starts || now >= Ends)) ||
            envelope.Sender.Length == 0 || message.Headers.Contains("Auto-Submitted") ||
            message.Headers.Any(h => h.Field.StartsWith("List-", StringComparison.OrdinalIgnoreCase)) ||
            message.Headers.Contains("Precedence") || message.Body is MultipartReport) return;
        var self = $"{account.LocalPart}@{account.Domain.Name}";
        if (self.Equals(envelope.Sender, StringComparison.OrdinalIgnoreCase) ||
            !message.To.Mailboxes.Concat(message.Cc.Mailboxes).Any(a => a.Address.Equals(self, StringComparison.OrdinalIgnoreCase))) return;
        const string kind = "vacation";
        var row = await db.MailInteractions.FindAsync([MailInteraction.KeyFor(account.Id, kind, envelope.Sender)], token);
        if (row != null && JsonSerializer.Deserialize<DateTimeOffset>(row.Payload).AddDays(Days) > now) return;
        await MailInteraction.ApplyAsync(db, new(account.Id, kind, envelope.Sender, row?.Version ?? 0, JsonSerializer.Serialize(now)), token);
        db.BounceNotifications.Add(new BounceNotification
        {
            JobId = SnowflakeIds.NewId(), DeliveryAttempt = 1, Sender = envelope.Sender, Recipient = self,
            Reason = AwayText, Kind = DeliveryNotificationKind.Vacation
        });
    }
}
