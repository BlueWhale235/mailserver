using MailServer.Api;
using MailServer.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MailServer.Tests;

public sealed class MonitorHistoryTests
{
    [Fact]
    public async Task RestartRecoversRecentSamplesAndPrunesExpiredHistory()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = new MonitorHistoryFile(directory.FullName);
            var old = new MonitorPoint(DateTimeOffset.UtcNow.AddHours(-25), null, 75, null, 1.5, null, 0);
            file.Save([old], old.At, false);
            var recent = old with { At = DateTimeOffset.UtcNow.AddHours(-2) };
            file.Save([recent], recent.At, false);

            async Task<MonitorPoint[]> StartAndStop()
            {
                using var monitor = new ResourceMonitor(new MonitorHistoryFile(directory.FullName), NullLogger<ResourceMonitor>.Instance);
                await monitor.StartAsync(CancellationToken.None);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (monitor.Recent(24).Length == 0)
                    await Task.Delay(10, timeout.Token);
                await monitor.StopAsync(CancellationToken.None);
                return monitor.Recent(24);
            }

            var first = await StartAndStop();
            Assert.Contains(recent with { Write = 1 }, first);
            Assert.DoesNotContain(first, sample => sample.At == old.At);
            Assert.Equal(2, first.Length);
            var second = await StartAndStop();
            Assert.Equal(first, second.Take(2));
            Assert.Equal(3, second.Length);
            Assert.True(File.Exists(Path.Combine(directory.FullName, "monitor.db")));
            Assert.DoesNotContain(file.Save([], old.At, true), sample => sample.At == old.At);
        }
        finally { directory.Delete(true); }
    }
}
