using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MailServer.Tests;

public sealed class OutboundReliabilityTests
{
    private static DeliveryJob Job() => new()
    {
        Sender = "sender@example.test", Recipient = "recipient@example.test", Attempts = 1,
        MessageId = 100, Message = new StoredMessage { ContentKey = new string('a', 64), EnvelopeFrom = "sender@example.test" }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MemberLeaseLossDoesNotCancelSharedSend(bool beforeSend)
    {
        using var lost = new CancellationTokenSource();
        var transport = new Transport();
        var batch = new DeliveryWorker.DeliveryBatch(2, transport, new MemoryStore(), default);
        var a = Job();
        var b = Job();
        var first = batch.DeliverAsync(a, lost.Token);
        if (beforeSend) lost.Cancel();
        var second = batch.DeliverAsync(b, default);
        await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        lost.Cancel();
        transport.Release.SetResult();
        Assert.True((await second).Succeeded);
        if (beforeSend)
        {
            Assert.Equal(b.Id, Assert.Single(transport.Sent));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
        else
        {
            Assert.True((await first).Succeeded);
            Assert.Equal([a.Id, b.Id], transport.Sent);
        }
    }

    [Fact]
    public async Task UnreadableAcceptanceDoesNotTurnIntoAPermissionToResend()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileMessageContentStore(Options.Create(new StorageOptions { RootPath = root.FullName }), null!);
            var receipts = new DeliveryReceiptStore(store);
            var job = Job();
            await receipts.SaveAsync(job, DeliveryResult.Success("250 accepted"), default);
            job.MessageId++;
            await Assert.ThrowsAsync<InvalidDataException>(() => receipts.ReadAsync(job, default));
            await Assert.ThrowsAsync<ArgumentException>(() => receipts.SaveAsync(job, DeliveryResult.Temporary("unknown"), default));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AmbiguousSendDoesNotTryAnotherMx()
    {
        var calls = 0;
        var result = await DirectMxTransport.DeliverAcrossMxAsync(["one", "two"], host =>
        {
            calls++;
            return Task.FromResult(DeliveryResult.Temporary("unknown", host, new("SMTP", FailureCategory: "smtp-ambiguous")));
        }, () => throw new InvalidOperationException());
        Assert.Equal(1, calls);
        Assert.False(result.PermanentFailure);
        Assert.False(result.Succeeded);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task AcceptedMailRetriesOnlyCompletionAndSurvivesWorkerReplacement(int outages)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var job = Job();
            var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "aa", "aa"));
            var path = Path.Combine(directory.FullName, job.Message.ContentKey + ".eml");
            await File.WriteAllTextAsync(path, "test");
            var store = new FileMessageContentStore(Options.Create(new StorageOptions { RootPath = root.FullName }), null!);
            var queue = new Queue(outages);
            var transport = new Transport();
            using var services = new ServiceCollection().BuildServiceProvider();
            var plugins = new PluginCatalog();
            var pipeline = new PluginPipeline(services, plugins, new ManifestDefaultPluginSettingsProvider(plugins),
                NullLogger<PluginPipeline>.Instance);
            var options = new DeliveryOptions { RetryLifetimeHours = 1 };
            DeliveryWorker Worker() => new(queue, store, transport, pipeline, null!, Options.Create(options),
                NullLogger<DeliveryWorker>.Instance);
            using (var worker = Worker())
                await worker.ProcessAsync(new(job, "first", 1, DateTimeOffset.UtcNow.AddMinutes(1)), options, default);
            Assert.Single(transport.Sent);
            var receipts = new DeliveryReceiptStore(store);
            if (outages == 4)
            {
                var receipt = await receipts.ReadAsync(job, default);
                Assert.NotNull(receipt);
                Assert.True(receipt.Succeeded);
                Assert.DoesNotContain("private@example.test", receipt.Response);
                File.Delete(path);
                job.Attempts++;
                job.CreatedAt = DateTimeOffset.UtcNow.AddHours(-2);
                using var replacement = Worker();
                await replacement.ProcessAsync(new(job, "next", 2, DateTimeOffset.UtcNow.AddMinutes(1)), options, default);
            }
            Assert.Single(transport.Sent);
            Assert.Equal(outages + 1, queue.Calls);
            Assert.True(queue.Result?.Succeeded);
            Assert.Null(await receipts.ReadAsync(job, default));
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class Queue(int failures) : IDeliveryQueue
    {
        public int Calls;
        public DeliveryResult? Result;
        public Task<DeliveryCompletion> CompleteAsync(DeliveryLease lease, DeliveryResult result, CancellationToken token)
        {
            if (++Calls <= failures) throw new IOException("Connection unavailable.");
            Result = result;
            return Task.FromResult(new DeliveryCompletion(true, DeliveryStatus.Delivered, false));
        }
        public Task<bool> RenewAsync(DeliveryLease lease, TimeSpan duration, CancellationToken token) => Task.FromResult(true);
        public Task<IReadOnlyList<DeliveryLease>> LeaseAsync(string owner, int count, TimeSpan duration, CancellationToken token) => throw new NotSupportedException();
        public Task RetryNowAsync(long jobId, CancellationToken token, int? expectedAttempts = null) => throw new NotSupportedException();
        public Task DeleteAsync(long jobId, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class Transport : IBatchOutboundTransport
    {
        public readonly List<long> Sent = [];
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<DeliveryResult> DeliverAsync(DeliveryJob job, Stream content, CancellationToken token)
        {
            Sent.Add(job.Id);
            return Task.FromResult(DeliveryResult.Success("250 accepted private@example.test"));
        }
        public async Task<IReadOnlyDictionary<long, DeliveryResult>> DeliverBatchAsync(IReadOnlyList<DeliveryJob> jobs, Stream content, CancellationToken token)
        {
            Sent.AddRange(jobs.Select(x => x.Id));
            Started.SetResult();
            await Release.Task.WaitAsync(token);
            return jobs.ToDictionary(x => x.Id, _ => DeliveryResult.Success("250 accepted"));
        }
    }

    private sealed class MemoryStore : IMessageContentStore
    {
        public Task<Stream> OpenReadAsync(string key, CancellationToken token) => Task.FromResult<Stream>(new MemoryStream());
        public Task<ContentDescriptor> SaveAsync(Stream content, CancellationToken token) => throw new NotSupportedException();
        public Task DeleteIfUnreferencedAsync(string key, CancellationToken token) => throw new NotSupportedException();
    }
}
