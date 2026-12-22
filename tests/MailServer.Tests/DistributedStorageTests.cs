using System.Text;
using System.Text.Json;
using MailServer.Domain;
using MailServer.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MailServer.Tests;

public sealed class DistributedStorageTests
{
    private static TestMailDbContextFactory Factory() => new(new DbContextOptionsBuilder<MailDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task F01_SharedRootRequiresMountMarkerAndSupportsIndependentReaders()
    {
        using var temp = new Temp();
        var options = Options.Create(new StorageOptions { RootPath = temp.Path, RequireExistingRoot = true, RequiredMarkerFile = ".mounted" });
        var store = new FileMessageContentStore(options, Factory());
        await Assert.ThrowsAsync<IOException>(() => store.CheckHealthAsync(default));
        await File.WriteAllTextAsync(System.IO.Path.Combine(temp.Path, ".mounted"), "mailstore");
        await store.CheckHealthAsync(default);
        var descriptor = await store.SaveAsync(new MemoryStream("hello"u8.ToArray()), default);
        var second = new FileMessageContentStore(options, Factory());
        await using var read = await second.OpenReadAsync(descriptor.Key, default);
        Assert.Equal("hello", await new StreamReader(read).ReadToEndAsync());
        Assert.False(await store.TryDeleteUnreferencedAsync(descriptor.Key, DateTimeOffset.UtcNow, default));
        Assert.False(await store.TryDeleteUnreferencedAsync("legacy-invalid-key", DateTimeOffset.UtcNow, default));
        File.Delete(System.IO.Path.Combine(temp.Path, ".mounted"));
        await Assert.ThrowsAsync<IOException>(() => second.ExistsAsync(descriptor.Key, default));
    }

    [Fact]
    public async Task FilePaginationExcludesStagingAndDeletionPreservesReferences()
    {
        using var temp = new Temp();
        var factory = Factory();
        var store = new FileMessageContentStore(Options.Create(new StorageOptions { RootPath = temp.Path }), factory);
        var keys = new List<string>();
        for (var i = 0; i < 3; i++) keys.Add((await store.SaveAsync(new MemoryStream(Encoding.UTF8.GetBytes("body" + i)), default)).Key);
        Directory.CreateDirectory(System.IO.Path.Combine(temp.Path, ".tmp"));
        await File.WriteAllTextAsync(System.IO.Path.Combine(temp.Path, ".tmp", keys[0] + ".eml"), "incomplete");
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await store.ListAsync(cursor, 1, default);
            seen.AddRange(page.Items.Select(x => x.Key)); cursor = page.ContinuationToken;
        } while (cursor is not null);
        Assert.Equal(keys.Order(), seen.Order());
        await using (var db = factory.CreateDbContext())
        {
            db.Messages.Add(new StoredMessage { ContentKey = keys[0], EnvelopeFrom = "sender@example.test" }); await db.SaveChangesAsync();
        }
        foreach (var key in keys) File.SetLastWriteTimeUtc(System.IO.Path.Combine(temp.Path, key[..2], key[2..4], key + ".eml"), DateTime.UtcNow.AddHours(-2));
        Assert.False(await store.TryDeleteUnreferencedAsync(keys[0], DateTimeOffset.UtcNow, default));
        Assert.True(await store.TryDeleteUnreferencedAsync(keys[1], DateTimeOffset.UtcNow, default));
        Assert.True(await store.ExistsAsync(keys[0], default));
        Assert.False(await store.ExistsAsync(keys[1], default));
    }

    [Fact]
    public void F02_UnsupportedProviderCannotSilentlySwitchToLocalStorage()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Provider"] = "Unknown"
        }).Build();
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddMailServerInfrastructure(config));
        Assert.Contains("Storage:Provider", error.Message);
    }

    [Theory]
    [InlineData("smtp")]
    [InlineData("imap")]
    [InlineData("api")]
    public void NodeBudgetIsIndependentOfRoleAndOverridesGlobalProfile(string role)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Node:Enabled"] = "true", ["Node:Id"] = "node-a", ["Node:CacheBytes"] = "10485760", ["Node:DeliveryConcurrency"] = "3" }).Build();
        var runtime = new ResourceRuntime(role, config);
        using var cache = new ConfigurationSnapshotCache(Options.Create(new ConfigurationCacheOptions()), NullLogger<ConfigurationSnapshotCache>.Instance);
        runtime.Apply("1gb", cache);
        Assert.Equal(10485760, runtime.Snapshot().CacheBudgetBytes);
        Assert.Equal(3, runtime.Snapshot().DeliveryLimit);
        Assert.Throws<InvalidOperationException>(() => SnowflakeProcess.Acquire(config, role));
    }

    [Fact]
    public async Task NodeStatusSeparatesLiveStaleAndInvalidHeartbeats()
    {
        var factory = Factory();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Node:Enabled"] = "true" }).Build();
        var runtime = new ResourceRuntime("api", config);
        using var cache = new ConfigurationSnapshotCache(Options.Create(new ConfigurationCacheOptions()), NullLogger<ConfigurationSnapshotCache>.Instance);
        using var fetch = new MessageFetchMetadataCache(factory, runtime);
        using var diagnostics = new PerformanceCollector(runtime);
        using var service = new NodeStatusService(factory, runtime, cache, fetch, diagnostics, config, NullLogger<NodeStatusService>.Instance);
        var json = JsonSerializer.Serialize(new NodeRuntimeSnapshot(runtime.Snapshot(), 123, 456, 1, "File", "node"));
        await using (var db = factory.CreateDbContext())
        {
            db.ConfigurationProcessStatuses.AddRange(
                new ConfigurationProcessStatus { ProcessId = "live", InstanceName = "smtp-a", Roles = "smtp", LastSeenAt = DateTimeOffset.UtcNow, ResourceStatusJson = json },
                new ConfigurationProcessStatus { ProcessId = "old", InstanceName = "imap-a", Roles = "imap", LastSeenAt = DateTimeOffset.UtcNow.AddMinutes(-2), ResourceStatusJson = json },
                new ConfigurationProcessStatus { ProcessId = "invalid", InstanceName = "worker-a", Roles = "worker", LastSeenAt = DateTimeOffset.UtcNow, ResourceStatusJson = "{" });
            await db.SaveChangesAsync();
        }
        var nodes = await service.ListAsync(default);
        Assert.Equal("online", nodes.Single(x => x.InstanceId == "live").State);
        Assert.Equal("offline", nodes.Single(x => x.InstanceId == "old").State);
        Assert.Equal("unknown", nodes.Single(x => x.InstanceId == "invalid").State);
    }

    private sealed class Temp : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mail-distributed-" + Guid.NewGuid());
        public Temp() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
