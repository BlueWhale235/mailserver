using System.Text.Json;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace MailServer.Infrastructure;

public sealed record AttendanceChange(string Address, string Status, string Instance, string Stamp, int Sequence);

public sealed record MeetingState(MeetingData Event, string RequestId, HashSet<string> Exclusions,
    Dictionary<string, Dictionary<string, string>> InstanceReplies)
{
    public List<AttendanceChange> History { get; init; } = [];
    public DateTimeOffset? RemindedAt { get; init; }

    internal void Record(string guest, string status, string instance, string stamp)
    {
        ReplyTimes[instance + "|" + guest] = stamp;
        History.Add(new(guest, status, instance, stamp, Event.Sequence));
        if (History.Count > 200) History.RemoveRange(0, History.Count - 200);
    }

    public Dictionary<string, string> ReplyTimes { get; init; } = new();
}

public sealed class MeetingService(IDbContextFactory<MailDbContext> factory, IInboundMessageService inbound)
{
    private const string Kind = "meeting";

    private static string Email(string value)
    {
        if (value.Length > 254 || !MailboxAddress.TryParse(value, out var parsed) || parsed.Address != value ||
            !value.Contains('@') || value.Any(c => c <= ' ' || c >= 127 || c is '?' or '#' or '%'))
            throw new ArgumentException("Invalid meeting address.");
        return AddressParser.NormalizeEnvelope(value);
    }

    private static async Task<(long Id, string Address)> ActorAsync(MailDbContext db, long id, CancellationToken token)
    {
        var address = await db.Accounts.Where(a => a.Id == id && a.IsEnabled && a.Domain.IsActive)
            .Select(a => a.LocalPart + "@" + a.Domain.Name).SingleOrDefaultAsync(token);
        return (id, address ?? throw new UnauthorizedAccessException());
    }

    private static async Task<(long Owner, long Version, MeetingState State)> LoadAsync(
        MailDbContext db, string actor, string organizer, string uid, CancellationToken token)
    {
        if (uid.Length is 0 or > 255 || !AddressParser.TrySplit(organizer, out var name, out var domain))
            throw new ArgumentException("Invalid meeting key.");
        var owner = await db.Accounts.Where(a => a.LocalPart == name && a.Domain.Name == domain && a.IsEnabled && a.Domain.IsActive)
            .Select(a => (long?)a.Id).SingleOrDefaultAsync(token) ?? throw new KeyNotFoundException();
        var row = await db.MailInteractions.FindAsync([MailInteraction.KeyFor(owner, Kind, uid)], token)
            ?? throw new KeyNotFoundException();
        var state = JsonSerializer.Deserialize<MeetingState>(row.Payload)!;
        if (actor != state.Event.Organizer && !state.Event.Guests.ContainsKey(actor)) throw new KeyNotFoundException();
        return (owner, row.Version, state);
    }

    public async Task<MeetingState> GetAsync(long account, string organizer, string uid, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var actor = await ActorAsync(db, account, token);
        return (await LoadAsync(db, actor.Address, organizer, uid, token)).State;
    }

    public async Task<MeetingState> SaveAsync(long account, string requestId, string uid, int expected,
        string title, string location, string description, string start, string end, IEnumerable<string> guests,
        string rule, CancellationToken token)
    {
        if (!Guid.TryParse(requestId, out var id) || string.IsNullOrWhiteSpace(title) || title.Length > 255 ||
            location.Length > 512 || description.Length > 8192 || title.Any(char.IsControl) || location.Any(char.IsControl) ||
            rule.Length > 256 || rule.Any(char.IsControl)) throw new ArgumentException("Invalid meeting fields.");
        if (rule.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(rule,
                @"^FREQ=(DAILY|WEEKLY|MONTHLY|YEARLY)(;INTERVAL=[1-9][0-9]?)?(;COUNT=[1-9][0-9]{0,2})?$"))
            throw new ArgumentException("Unsupported recurrence rule.");
        var from = MeetingContent.Date(start);
        var to = MeetingContent.Date(end);
        if (from.HasTime != to.HasTime || from.Value >= to.Value) throw new ArgumentException("Invalid meeting dates.");
        await using var db = await factory.CreateDbContextAsync(token);
        var actor = await ActorAsync(db, account, token);
        var addresses = guests.Take(101).Select(Email).Distinct(StringComparer.Ordinal).ToArray();
        if (addresses.Length is 0 or > 100 || addresses.Contains(actor.Address)) throw new ArgumentException("Invalid guest list.");
        var key = uid.Length == 0 ? $"{account}.{id:N}@{actor.Address.Split('@')[^1]}" : uid;
        if (key.Length > 255) throw new ArgumentException("Invalid UID.");
        var row = await db.MailInteractions.FindAsync([MailInteraction.KeyFor(account, Kind, key)], token);
        var old = row is null ? null : JsonSerializer.Deserialize<MeetingState>(row.Payload);
        if (old?.RequestId == id.ToString("N")) return old;
        if (old is null && uid.Length > 0) throw new KeyNotFoundException();
        if (old != null && (uid.Length == 0 || old.Event.Cancelled || expected != old.Event.Sequence ||
            !old.Event.Guests.Keys.ToHashSet().SetEquals(addresses)))
            throw new InvalidOperationException("Meeting changed or guest list differs.");
        var data = new MeetingData(key, actor.Address, old is null ? 0 : checked(expected + 1), "REQUEST", title,
            location, description, start, end, from.HasTime ? "UTC" : "", !from.HasTime,
            addresses.ToDictionary(a => a, _ => "NEEDS-ACTION"), Rule: rule);
        var state = new MeetingState(data, id.ToString("N"), old?.Exclusions ?? [], []) { History = old?.History ?? [] };
        return await SendAsync(actor, account, row?.Version ?? 0, state, data, addresses, token);
    }

    public async Task<MeetingState> ReplyAsync(long account, string organizer, string uid, int sequence, string status,
        string instance, CancellationToken token)
    {
        if (status is not ("ACCEPTED" or "TENTATIVE" or "DECLINED")) throw new ArgumentException("Invalid response.");
        await using var db = await factory.CreateDbContextAsync(token);
        var actor = await ActorAsync(db, account, token);
        var (owner, version, state) = await LoadAsync(db, actor.Address, organizer, uid, token);
        var data = state.Event;
        if (!data.Guests.ContainsKey(actor.Address)) throw new UnauthorizedAccessException();
        if (data.Cancelled || sequence != data.Sequence || state.Exclusions.Contains(instance))
            throw new InvalidOperationException("Meeting is cancelled or out of date.");
        var votes = data.Guests;
        if (instance.Length > 0)
        {
            ValidateInstance(data, instance);
            if (!state.InstanceReplies.TryGetValue(instance, out votes))
                state.InstanceReplies[instance] = votes = new();
        }
        if (votes.GetValueOrDefault(actor.Address) == status) return state;
        votes[actor.Address] = status;
        state.Record(actor.Address, status, instance, DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        return await SendAsync(actor, owner, version, state, data with
        {
            Method = "REPLY", Guests = new() { [actor.Address] = status }, Instance = instance
        }, [data.Organizer], token);
    }

    public async Task<HashSet<string>> HostedDomainsAsync(MeetingState state, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var domains = state.Event.Guests.Keys.Select(address => address.Split('@')[^1]).Distinct();
        return (await db.Domains.Where(x => x.IsActive).WhereAny(domains, name => x => x.Name == name)
            .Select(x => x.Name).ToListAsync(token)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<MeetingState> RemindAsync(long account, string uid, int sequence, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var actor = await ActorAsync(db, account, token);
        var (owner, version, state) = await LoadAsync(db, actor.Address, actor.Address, uid, token);
        var data = state.Event;
        if (owner != account || data.Organizer != actor.Address || data.Cancelled || data.Sequence != sequence ||
            state.RemindedAt > DateTimeOffset.UtcNow.AddMinutes(-5)) throw new InvalidOperationException();
        var pending = data.Guests.Where(x => x.Value == "NEEDS-ACTION").ToDictionary();
        if (pending.Count == 0) throw new InvalidOperationException();
        return await SendAsync(actor, owner, version, state with { RemindedAt = DateTimeOffset.UtcNow },
            data with { Method = "REQUEST", Guests = pending }, pending.Keys.ToArray(), token);
    }

    public async Task<MeetingState> CancelAsync(long account, string uid, int sequence, string instance, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var actor = await ActorAsync(db, account, token);
        var (_, version, state) = await LoadAsync(db, actor.Address, actor.Address, uid, token);
        var data = state.Event;
        if (data.Cancelled || state.Exclusions.Contains(instance)) return state;
        if (data.Sequence != sequence) throw new InvalidOperationException("Meeting changed.");
        if (instance.Length > 0)
        {
            ValidateInstance(data, instance);
            state.Exclusions.Add(instance);
            state.InstanceReplies.Remove(instance);
        }
        data = data with { Sequence = checked(sequence + 1), Cancelled = instance.Length == 0 };
        return await SendAsync(actor, account, version, state with { Event = data },
            data with { Method = "CANCEL", Instance = instance }, data.Guests.Keys.ToArray(), token);
    }

    internal static async Task<string?> VerifyExternalReplyAsync(InboundAuthentication? authentication,
        InboundEnvelope envelope, MimeMessage message, MeetingData reply, CancellationToken token)
    {
        if (authentication == null || envelope.SmtpPeer is not { } peer || envelope.AuthenticatedUser != null ||
            reply.Guests.Count != 1 || !envelope.Recipients.Contains(reply.Organizer, StringComparer.OrdinalIgnoreCase) ||
            message.Headers.Count(h => h.Id == HeaderId.From) != 1 || message.From.Count != 1 ||
            message.From[0] is not MailboxAddress from || !AddressParser.TrySplit(from.Address, out _, out var domain) ||
            !string.Equals(reply.Guests.Single().Key, from.Address, StringComparison.OrdinalIgnoreCase)) return null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            // Aligned DKIM covers the calendar even when a provider uses a separate bounce address.
            var signed = await authentication.VerifyAsync(message, limit.Token);
            if (signed.Domains.Contains(domain)) return AddressParser.Normalize(from.Address);
            if (!string.Equals(envelope.Sender, from.Address, StringComparison.OrdinalIgnoreCase)) return null;
            return await authentication.CheckSpfAsync(peer, domain, limit.Token) == "pass"
                ? AddressParser.Normalize(from.Address) : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is not OutOfMemoryException)
        {
            return null;
        }
    }

    internal static async Task TrackReplyAsync(MailDbContext db, InboundEnvelope envelope, MimeMessage message,
        MeetingData reply, string? externalGuest, CancellationToken token)
    {
        if (reply.Method != "REPLY" || reply.Guests.Count != 1 || reply.StampUtc.Length == 0 ||
            !envelope.Recipients.Contains(reply.Organizer, StringComparer.OrdinalIgnoreCase) ||
            message.From.Count != 1 || message.From[0] is not MailboxAddress from ||
            !AddressParser.TrySplit(reply.Organizer, out _, out _)) return;
        string guest;
        if (envelope.AuthenticatedAccountId is { } id)
        {
            guest = (await ActorAsync(db, id, token)).Address;
            if (from.Address != guest || envelope.Sender != guest) return;
        }
        else
        {
            if (externalGuest == null || !AddressParser.TrySplit(externalGuest, out _, out var domain) ||
                await db.Domains.IgnoreQueryFilters().AnyAsync(x => x.Name == domain, token)) return;
            guest = externalGuest;
        }
        var attendee = reply.Guests.Single();
        var status = attendee.Value.ToUpperInvariant();
        if (!string.Equals(attendee.Key, guest, StringComparison.OrdinalIgnoreCase) ||
            status is not ("ACCEPTED" or "DECLINED" or "TENTATIVE")) return;
        try
        {
            var (owner, version, state) = await LoadAsync(db, guest, reply.Organizer, reply.Uid, token);
            if (state.Event.Cancelled || state.Event.Sequence != reply.Sequence || !state.Event.Guests.ContainsKey(guest) ||
                state.Exclusions.Contains(reply.Instance) || state.Event.Organizer != reply.Organizer) return;
            var key = reply.Instance + "|" + guest;
            if (string.CompareOrdinal(state.ReplyTimes.GetValueOrDefault(key), reply.StampUtc) >= 0) return;
            var votes = state.Event.Guests;
            if (reply.Instance.Length > 0)
            {
                ValidateInstance(state.Event, reply.Instance);
                if (!state.InstanceReplies.TryGetValue(reply.Instance, out votes))
                    state.InstanceReplies[reply.Instance] = votes = new();
            }
            votes[guest] = status;
            state.Record(guest, status, reply.Instance, reply.StampUtc);
            await MailInteraction.ApplyAsync(db, new(owner, Kind, reply.Uid, version, JsonSerializer.Serialize(state)), token);
        }
        catch (KeyNotFoundException) { /* Reply to an external or unknown meeting. */ }
        catch (ArgumentException) { /* Invalid instance. Deliver the email without changing meeting state. */ }
    }

    private static void ValidateInstance(MeetingData data, string instance)
    {
        if (data.Rule.Length == 0 || MeetingContent.Date(instance).HasTime == data.AllDay ||
            string.CompareOrdinal(instance, data.Start) < 0) throw new ArgumentException("Invalid recurrence ID.");
        var target = MeetingContent.Date(instance).Value;
        var start = MeetingContent.Date(data.Start).Value;
        var rule = new Ical.Net.DataTypes.RecurrenceRule(data.Rule);
        var count = rule.Count ?? 10000;
        var current = start;
        for (var n = 0; n < count && current <= target; n++)
        {
            if (current == target) return;
            try
            {
                current = rule.Frequency switch
                {
                    Ical.Net.FrequencyType.Daily => current.AddDays(rule.Interval),
                    Ical.Net.FrequencyType.Weekly => current.AddDays(7 * rule.Interval),
                    Ical.Net.FrequencyType.Monthly => current.AddMonths(rule.Interval),
                    Ical.Net.FrequencyType.Yearly => current.AddYears(rule.Interval),
                    _ => throw new ArgumentException("Invalid recurrence rule.")
                };
            }
            catch (ArgumentOutOfRangeException) { break; }
        }
        throw new ArgumentException("Recurrence ID is outside the series.");
    }

    private async Task<MeetingState> SendAsync((long Id, string Address) actor, long owner, long version,
        MeetingState state, MeetingData wire, string[] recipients, CancellationToken token)
    {
        using var message = MeetingContent.Compose(wire, actor.Address, recipients);
        await using var stream = new MemoryStream();
        await message.WriteToAsync(stream, token);
        stream.Position = 0;
        await inbound.AcceptAsync(new InboundEnvelope(actor.Address, recipients, actor.Address, "local", "localhost", actor.Id)
        {
            SourceType = "meeting",
            Interaction = new(owner, Kind, state.Event.Uid, version, JsonSerializer.Serialize(state))
        }, stream, token);
        return state;
    }
}
