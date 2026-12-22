using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailServer.Infrastructure;

public sealed class BounceNotification
{
    public string? DsnOptions { get; set; }
    public long Id { get; set; } = SnowflakeIds.NewId();
    public long JobId { get; set; }
    public int DeliveryAttempt { get; set; }
    public required string Sender { get; set; }
    public required string Recipient { get; set; }
    public required string Reason { get; set; }
    public DeliveryNotificationKind Kind { get; set; }
    // The MySQL column stores whole seconds. An immediately eligible job must never round into the future.
    public DateTimeOffset? AvailableAt { get; set; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    public int Claims { get; set; }
    public string? LastError { get; set; }
}

internal sealed class BounceClaimLostException() : Exception("Delivery notification lease was superseded.");

public sealed class BounceNotificationWorker(IDbContextFactory<MailDbContext> factory,
    DeliveryNotificationService notifications, ILogger<BounceNotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessNextAsync(stoppingToken)) continue;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(error, "Unable to process pending delivery notifications.");
            }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    internal async Task<bool> ProcessNextAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var now = DateTimeOffset.UtcNow;
        var pending = await db.BounceNotifications.AsNoTracking().Where(x => x.AvailableAt <= now)
            .OrderBy(x => x.AvailableAt).ThenBy(x => x.Id).FirstOrDefaultAsync(token);
        if (pending is null) return false;

        var claimed = await db.BounceNotifications.Where(x => x.Id == pending.Id && x.Claims == pending.Claims
                && x.AvailableAt <= now)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Claims, x => x.Claims + 1)
                .SetProperty(x => x.AvailableAt, now.AddMinutes(5)), token);
        if (claimed == 0) return true;
        var claim = pending.Claims + 1;
        try
        {
            await notifications.SubmitAsync(pending.Sender, pending.Recipient, pending.Reason,
                pending.JobId.ToString(), pending.DeliveryAttempt, pending.Kind, (pending.Id, claim), token, pending.DsnOptions);
        }
        catch (BounceClaimLostException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var terminal = error is MailboxQuotaExceededException or DomainQuotaExceededException or FormatException;
            DateTimeOffset? next = terminal ? null : DateTimeOffset.UtcNow.AddMinutes(Math.Min(360, Math.Pow(2, Math.Min(claim - 1, 9))));
            await db.BounceNotifications.Where(x => x.Id == pending.Id && x.Claims == claim)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.AvailableAt, next)
                    .SetProperty(x => x.LastError, DeliverySessionSummary.SanitizeResponse(error.Message)), token);
            logger.LogWarning(error, "Delivery notification for job {JobId} failed. Next attempt {Next}.", pending.JobId, next);
        }
        return true;
    }
}
