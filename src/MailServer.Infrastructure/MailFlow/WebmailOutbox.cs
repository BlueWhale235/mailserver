using System.Text.Json;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailServer.Infrastructure;

// The due timestamp doubles as a concurrency token. A successful delivery consumes
// this exact revision inside the same transaction as the incoming message.
public sealed class WebmailOutbox(IDbContextFactory<MailDbContext> factory, IInboundMessageService inbound,
    ISmtpSenderAuthorizer authorizer, ILogger<WebmailOutbox> logger) : BackgroundService
{
    internal const string Kind = "webmail-outbox";
    private sealed record Delivery(string From, string[] To, byte[] Mime, int Attempts = 0);

    public static async Task EnqueueAsync(IDbContextFactory<MailDbContext> factory, long account, string from,
        string[] recipients, byte[] mime, DateTimeOffset due, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        db.MailInteractions.Add(new MailInteraction
        {
            Key = MailInteraction.KeyFor(account, Kind, Guid.NewGuid().ToString("N")),
            Kind = Kind, AccountId = account, Version = due.UtcTicks,
            Payload = JsonSerializer.Serialize(new Delivery(from, recipients, mime))
        });
        await db.SaveChangesAsync(token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await DispatchAsync(stoppingToken)) continue;
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Failed to check scheduled Webmail deliveries.");
            }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    internal async Task<bool> DispatchAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var now = DateTimeOffset.UtcNow.UtcTicks;
        var row = await db.MailInteractions.Where(x => x.Kind == Kind && x.Version <= now)
            .OrderBy(x => x.Version).FirstOrDefaultAsync(token);
        if (row == null) return false;
        Delivery? delivery = null;
        try
        {
            delivery = JsonSerializer.Deserialize<Delivery>(row.Payload)!;
            var address = await db.Accounts.Where(a => a.Id == row.AccountId && a.IsEnabled && a.Domain.IsActive)
                .Select(a => a.LocalPart + "@" + a.Domain.Name).SingleOrDefaultAsync(token);
            if (address == null || (!address.Equals(delivery.From, StringComparison.OrdinalIgnoreCase) &&
                !await authorizer.IsAuthorizedSenderAsync(row.AccountId, delivery.From, token)))
                throw new InvalidOperationException("Scheduled sender no longer authorized.");
            await using var content = new MemoryStream(delivery.Mime, writable: false);
            await inbound.AcceptAsync(new InboundEnvelope(delivery.From, delivery.To, address, "local", "webmail", row.AccountId)
                { SourceType = "webmail", ScheduledClaim = (row.Key, row.Version) }, content, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(error, "Scheduled delivery {Key} could not be accepted.", row.Key);
            var attempts = (delivery?.Attempts ?? 0) + 1;
            if (delivery != null) row.Payload = JsonSerializer.Serialize(delivery with { Attempts = attempts });
            row.Version = DateTimeOffset.UtcNow.AddMinutes(Math.Min(60, Math.Pow(2, attempts - 1))).UtcTicks;
            try { await db.SaveChangesAsync(token); }
            catch (DbUpdateConcurrencyException) { /* Another host already handled this revision. */ }
        }
        return true;
    }
}
