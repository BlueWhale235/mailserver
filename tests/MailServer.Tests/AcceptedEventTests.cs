using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.PluginSdk;
using MailServer.PluginSdk.Smtp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MailServer.Tests;

public sealed class AcceptedEventTests
{
    private sealed class Listener : IMessageAcceptedMiddleware
    {
        public readonly TaskCompletionSource Invoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<long> Attempts = [];
        public Task InvokeAsync(MessageAcceptedContext context, CancellationToken token)
        {
            Attempts.Add(context.MessageId);
            Invoked.TrySetResult();
            return Attempts.Count == 1 ? Task.FromException(new IOException("offline")) : Task.CompletedTask;
        }
    }

    [Fact]
    public async Task NotificationIsRetriedAfterLeaseAndRemovedOnlyAfterSuccess()
    {
        SqliteNative.Initialize();
        await using var connection = new SqliteConnection($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        await connection.OpenAsync();
        var factory = new TestMailDbContextFactory(new DbContextOptionsBuilder<MailDbContext>().UseSqlite(connection.ConnectionString).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.AcceptedEvents.Add(AcceptedEvent.Create(42, new InboundEnvelope("sender@example.test",
            ["recipient@example.test"], null, "local", "test")));
        await db.SaveChangesAsync();
        var listener = new Listener();
        var catalog = new PluginCatalog();
        var registrations = new ServiceCollection()
            .AddSingleton<IMessageAcceptedMiddleware>(listener)
            .AddSingleton<IDbContextFactory<MailDbContext>>(factory)
            .AddSingleton(sp => new PluginPipeline(sp, catalog, new ManifestDefaultPluginSettingsProvider(catalog),
                NullLogger<PluginPipeline>.Instance));
        await using var services = registrations.BuildServiceProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task DispatchOnce(bool retry = false)
        {
            using var worker = new AcceptedEventDispatcher(services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<AcceptedEventDispatcher>.Instance);
            await worker.StartAsync(timeout.Token);
            await listener.Invoked.Task.WaitAsync(timeout.Token);
            while (retry ? await db.AcceptedEvents.AnyAsync(timeout.Token) :
                !await db.AcceptedEvents.AnyAsync(x => x.Attempts == 1, timeout.Token))
                await Task.Delay(20, timeout.Token);
            await worker.StopAsync(timeout.Token);
        }
        await DispatchOnce();
        var pending = await db.AcceptedEvents.AsNoTracking().SingleAsync();
        Assert.Equal(1, pending.Attempts);
        Assert.True(pending.Due > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await db.AcceptedEvents.ExecuteUpdateAsync(s => s.SetProperty(x => x.Due, 0L));
        await DispatchOnce(true);
        Assert.Equal(new long[] { 42, 42 }, listener.Attempts);
        Assert.Empty(await db.AcceptedEvents.AsNoTracking().ToListAsync());
    }
}