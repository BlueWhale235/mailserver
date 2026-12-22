using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MailServer.Infrastructure;
using MailServer.Webmail.V1;
using Microsoft.EntityFrameworkCore;

namespace MailServer.Api;

// Version is the optimistic concurrency stamp and UTC expiry in milliseconds.
// Only the SHA-256 digest of the random browser secret enters the database.
internal sealed class WebmailSessions(IDbContextFactory<MailDbContext> factory, WebmailHosting options,
    WebmailCredentials credentials, ILogger<WebmailSessions> log)
{
    internal const string Kind = "webmail-session-v1";
    internal sealed record State(string Id, string DeviceId, string DeviceName, DateTimeOffset Created,
        DateTimeOffset Active, DateTimeOffset Absolute, string Stamp);
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static State Parse(MailInteraction row) => JsonSerializer.Deserialize<State>(row.Payload)!;
    private long Expiry(State state) => Math.Min(state.Absolute.ToUnixTimeMilliseconds(),
        state.Active.AddMinutes(options.IdleMinutes).ToUnixTimeMilliseconds());

    public async Task<LoginResponse> StartAsync(long id, string passwordHash, string address,
        MailServer.Webmail.V1.LoginRequest input, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var secret = RandomNumberGenerator.GetHexString(64);
        var state = new State(Guid.NewGuid().ToString("N"), Hash(input.DeviceId),
            new string(input.DeviceName.Where(c => !char.IsControl(c)).Take(96).ToArray()),
            now, now, now.AddDays(input.Remember ? options.RememberDays : options.SessionDays), Hash(passwordHash));
        await using var db = await factory.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        var rows = await db.MailInteractions.Where(x => x.Kind == Kind && x.AccountId == id).ToListAsync(token);
        var keep = rows.Where(x => x.Version > now.ToUnixTimeMilliseconds() && Parse(x).Stamp == state.Stamp)
            .OrderByDescending(x => Parse(x).Active).Take(options.MaxSessions - 1).ToHashSet();
        db.MailInteractions.RemoveRange(rows.Where(x => !keep.Contains(x)));
        var row = new MailInteraction { Key = Hash(secret), Kind = Kind, AccountId = id,
            Payload = JsonSerializer.Serialize(state), Version = Expiry(state) };
        db.MailInteractions.Add(row);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        var result = Issue(row, address, state);
        result.Refresh = secret;
        return result;
    }

    private LoginResponse Issue(MailInteraction row, string address, State state)
    {
        var access = credentials.Issue(row.Key);
        return new LoginResponse { Credential = access.Token, AccountId = row.AccountId,
            AbsoluteExpiry = Timestamp.FromDateTimeOffset(state.Absolute),
            Session = new Session { Address = address, ExpiresAt = Timestamp.FromDateTimeOffset(access.ExpiresAt) } };
    }

    public async Task<(MailInteraction Row, string Address, State State)> ResolveAsync(string key, bool active, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var found = await (from row in db.MailInteractions.AsNoTracking()
            join account in db.Accounts on row.AccountId equals account.Id
            where row.Key == key && row.Kind == Kind && account.IsEnabled && account.Domain.IsActive
            select new { Row = row, Address = account.LocalPart + "@" + account.Domain.Name, account.PasswordHash })
            .SingleOrDefaultAsync(token);
        var now = DateTimeOffset.UtcNow;
        if (found is null || found.Row.Version <= now.ToUnixTimeMilliseconds())
        {
            log.LogInformation("Webmail session denied: {Reason}", found is null ? "revoked-or-disabled" : "expired");
            throw WebmailCredentials.Unauthorized();
        }
        var state = Parse(found.Row);
        if (state.Stamp != Hash(found.PasswordHash))
        {
            await db.MailInteractions.Where(x => x.Key == key && x.Kind == Kind).ExecuteDeleteAsync(token);
            log.LogInformation("Webmail session revoked after password change for {Id}", found.Row.AccountId);
            throw WebmailCredentials.Unauthorized();
        }
        if (active && now - state.Active >= TimeSpan.FromMinutes(Math.Min(5, options.IdleMinutes / 3)))
        {
            state = state with { Active = now };
            var payload = JsonSerializer.Serialize(state);
            var expiry = Expiry(state);
            await db.MailInteractions.Where(x => x.Key == key && x.Kind == Kind && x.Version == found.Row.Version)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Payload, payload).SetProperty(x => x.Version, expiry), token);
        }
        return (found.Row, found.Address, state);
    }

    public async Task<LoginResponse> RenewAsync(RenewRequest request, CancellationToken token)
    {
        if (request.Refresh.Length != 64 || !request.Refresh.All(Uri.IsHexDigit)) throw WebmailCredentials.Unauthorized();
        var found = await ResolveAsync(Hash(request.Refresh), request.Active, token);
        return Issue(found.Row, found.Address, found.State);
    }

    public async Task<DeviceList> DevicesAsync(string key, string revoke, CancellationToken token)
    {
        var current = await ResolveAsync(key, false, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rows = await db.MailInteractions.AsNoTracking().Where(x => x.AccountId == current.Row.AccountId &&
            x.Kind == Kind && x.Version > now).ToListAsync(token);
        var list = new DeviceList();
        foreach (var row in rows)
        {
            var state = Parse(row);
            if (state.Stamp != current.State.Stamp) continue;
            if (revoke == state.Id || (revoke == "current" && row.Key == key) || (revoke == "others" && row.Key != key))
            {
                await db.MailInteractions.Where(x => x.Key == row.Key && x.Kind == Kind).ExecuteDeleteAsync(token);
                log.LogInformation("Revoked Webmail device {Device} for {Account}", state.Id, row.AccountId);
                continue;
            }
            list.Items.Add(new DeviceInfo { Id = state.Id, Current = row.Key == key, DeviceName = state.DeviceName,
                CreatedAt = Timestamp.FromDateTimeOffset(state.Created), LastActiveAt = Timestamp.FromDateTimeOffset(state.Active) });
        }
        return list;
    }
}

internal sealed class WebmailSessionCleanup(IDbContextFactory<MailDbContext> factory, ILogger<WebmailSessionCleanup> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        while (await timer.WaitForNextTickAsync(token))
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(token);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.MailInteractions.Where(x => x.Kind == WebmailSessions.Kind && x.Version <= now).ExecuteDeleteAsync(token);
            }
            catch (Exception e) when (!token.IsCancellationRequested) { log.LogWarning(e, "Session cleanup failed"); }
        }
    }
}