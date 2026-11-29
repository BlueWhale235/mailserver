using System.Diagnostics;
using System.Net.NetworkInformation;
using MailServer.Infrastructure;

namespace MailServer.Api;

internal sealed class ResourceMonitor(MonitorHistoryFile file, ILogger<ResourceMonitor> logger) : BackgroundService
{
    private readonly Queue<MonitorPoint> history = new();
    private readonly object gate = new();
    private sealed record Counters(long Busy, long Total, long DiskRead, long DiskWrite, long Received, long Sent, long Time);

    public MonitorPoint[] Recent(int hours)
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-hours);
        lock (gate) return history.Where(p => p.At >= cutoff).ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var windows = OperatingSystem.IsWindows() ? new WindowsMonitorCounters() : null;
        Counters? previous = null;
        var pending = new Queue<MonitorPoint>();
        var restore = true;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            var now = DateTimeOffset.UtcNow;
            var memory = OperatingSystem.IsLinux() ? ReadMemory() : null;
            var cpu = OperatingSystem.IsLinux() ? ReadCpu() : (Busy: -1L, Total: -1L);
            var disk = OperatingSystem.IsLinux() ? ReadDisk() : (Read: -1L, Write: -1L);
            var net = ReadNetwork();
            var current = new Counters(cpu.Busy, cpu.Total, disk.Read, disk.Write, net.Received, net.Sent, Stopwatch.GetTimestamp());
            var seconds = previous is null ? 0 : Stopwatch.GetElapsedTime(previous.Time, current.Time).TotalSeconds;
            double? Rate(long value, long? old) => old is >= 0 && value >= old && seconds > 0 ? (value - old.Value) / seconds / 1024 : null;
            double? usage = previous is { Total: >= 0 } && cpu.Total > previous.Total && cpu.Busy >= previous.Busy
                ? Math.Clamp(100d * (cpu.Busy - previous.Busy) / (cpu.Total - previous.Total), 0, 100) : null;
            var native = windows?.Collect();
            var point = new MonitorPoint(now, WholePercent(native?.Cpu ?? usage), WholePercent(native?.Memory ?? memory),
                WholeRate(native?.Read ?? Rate(disk.Read, previous?.DiskRead)),
                WholeRate(native?.Write ?? Rate(disk.Write, previous?.DiskWrite)),
                WholeRate(Rate(net.Received, previous?.Received)), WholeRate(Rate(net.Sent, previous?.Sent)));
            pending.Enqueue(point);
            while (pending.Peek().At < now.AddHours(-24)) pending.Dequeue();
            MonitorPoint[] restored = [];
            try
            {
                restored = file.Save(pending, now, restore);
                restore = false;
                pending.Clear();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Data.Common.DbException or InvalidOperationException)
            {
                logger.LogWarning(error, "Could not persist resource monitor samples. Will retry on the next sample.");
            }
            lock (gate)
            {
                if (restored.Length > 0)
                {
                    history.Clear();
                    foreach (var sample in restored) history.Enqueue(sample);
                }
                else history.Enqueue(point);
                while (history.Peek().At < now.AddHours(-24)) history.Dequeue();
            }
            previous = current;
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static int? WholePercent(double? value) => value is double percent && double.IsFinite(percent)
        ? (int)Math.Round(Math.Clamp(percent, 0, 100), MidpointRounding.AwayFromZero) : null;

    private static double? WholeRate(double? value) => value is double rate && double.IsFinite(rate)
        ? Math.Truncate(rate) : null;

    private static string[] Lines(string path)
    {
        try { return File.ReadAllLines(path); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static (long Busy, long Total) ReadCpu()
    {
        var line = Lines("/proc/stat").FirstOrDefault();
        if (line is null) return (-1, -1);
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).ToArray();
        if (fields.Length < 5 || fields.Any(x => !long.TryParse(x, out _))) return (-1, -1);
        var ticks = fields.Select(long.Parse).ToArray();
        var total = ticks.Sum();
        return (total - ticks[3] - ticks[4], total);
    }

    private static double? ReadMemory()
    {
        var lines = Lines("/proc/meminfo");
        long Value(string key) => long.TryParse(lines.FirstOrDefault(x => x.StartsWith(key, StringComparison.Ordinal))?
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1), out var value) ? value : -1;
        var total = Value("MemTotal:");
        var available = Value("MemAvailable:");
        return total > 0 && available >= 0 ? 100d * (total - available) / total : null;
    }

    private static (long Read, long Write) ReadDisk()
    {
        long read = 0, write = 0;
        var found = false;
        foreach (var line in Lines("/proc/diskstats"))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Count whole hardware devices, excluding partitions and stacked virtual devices.
            if (f.Length < 10 || !Directory.Exists($"/sys/block/{f[2]}/device") ||
                !long.TryParse(f[5], out var reads) || !long.TryParse(f[9], out var writes)) continue;
            read += reads * 512;
            write += writes * 512;
            found = true;
        }
        return found ? (read, write) : (-1, -1);
    }

    private static (long Received, long Sent) ReadNetwork()
    {
        try
        {
            var stats = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.OperationalStatus == OperationalStatus.Up)
                .Select(n => n.GetIPStatistics()).ToArray();
            return stats.Length == 0 ? (-1, -1) : (stats.Sum(s => s.BytesReceived), stats.Sum(s => s.BytesSent));
        }
        catch (NetworkInformationException) { return (-1, -1); }
        catch (PlatformNotSupportedException) { return (-1, -1); }
    }
}
