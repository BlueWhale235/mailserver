using System.Text.Json;
using MailServer.Domain;
using MailServer.PluginSdk;
using MailServer.PluginSdk.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailServer.Infrastructure;

public sealed class AcceptedEvent
{
    public long MessageId { get; init; }
    public required string Payload { get; init; }
    public long Due { get; set; }
    public int Attempts { get; set; }

    public static AcceptedEvent Create(long id, InboundEnvelope envelope) => new()
    {
        MessageId = id,
        Payload = JsonSerializer.Serialize(new MessageAcceptedContext(id, envelope.Sender, envelope.Recipients,
            envelope.RemoteAddress, envelope.AuthenticatedUser))
    };
}

// At-least-once. Plugin implementations can deduplicate by MessageId.
public sealed class AcceptedEventDispatcher(IServiceScopeFactory scopes, ILogger<AcceptedEventDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (!scope.ServiceProvider.GetServices<IMessageAcceptedMiddleware>().Any()) return;
                var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MailDbContext>>();
                await using var db = await factory.CreateDbContextAsync(token);
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var rows = await db.AcceptedEvents.AsNoTracking().Where(x => x.Due <= now)
                    .OrderBy(x => x.Due).ThenBy(x => x.MessageId).Take(32).ToListAsync(token);
                if (rows.Count == 0) { await Task.Delay(1000, token); continue; }
                foreach (var row in rows)
                {
                    var claim = db.AcceptedEvents.Where(x => x.MessageId == row.MessageId && x.Attempts == row.Attempts);
                    var until = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120;
                    if (await claim.ExecuteUpdateAsync(s => s.SetProperty(x => x.Due, until)
                        .SetProperty(x => x.Attempts, x => x.Attempts + 1), token) != 1) continue;
                    try
                    {
                        await using var dispatch = scopes.CreateAsyncScope();
                        var pipeline = dispatch.ServiceProvider.GetRequiredService<PluginPipeline>();
                        var context = JsonSerializer.Deserialize<MessageAcceptedContext>(row.Payload)!;
                        await pipeline.OnMessageAcceptedAsync(context, token, retryOnError: true);
                        await db.AcceptedEvents.Where(x => x.MessageId == row.MessageId && x.Attempts == row.Attempts + 1)
                            .ExecuteDeleteAsync(token);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        logger.LogError(error, "Accepted notification {MessageId} failed on attempt {Attempt}", row.MessageId, row.Attempts + 1);
                    }
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                logger.LogError(error, "Could not poll SMTP acceptance outbox");
                await Task.Delay(5000, token);
            }
        }
    }
}