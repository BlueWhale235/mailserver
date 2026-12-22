using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.PluginSdk;
using MailServer.PluginSdk.Delivery;
using Microsoft.Extensions.Options;

namespace MailServer.Worker;

/// <summary>
/// 外发投递后台服务。它只租约并处理队列任务，任务状态转换由 IDeliveryQueue 统一落库。
/// </summary>
public sealed class DeliveryWorker(
    IDeliveryQueue queue,
    IMessageContentStore contentStore,
    IOutboundTransport transport,
    PluginPipeline pipeline,
    SystemSettingsService settings,
    IOptions<DeliveryOptions> deliveryDefaults,
    ILogger<DeliveryWorker> logger,
    ResourceRuntime? resources = null,
    DeliveryWakeSignal? deliveryWake = null) : BackgroundService
{
    private readonly string _owner = $"{Environment.MachineName}:{Environment.ProcessId}:{System.Guid.NewGuid()}";
    private readonly AdjustableConcurrencyLimit _deliveryLimit = resources?.Delivery ?? new(8);
    private readonly DeliveryReceiptStore? _receipts = contentStore is FileMessageContentStore files ? new(files) : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        resources?.SetServiceState("worker", "working");
        var running = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                running.RemoveAll(task => task.IsCompleted);
                if (_deliveryLimit.Available == 0)
                {
                    resources?.Telemetry.RecordOutboundDemand();
                    await Task.WhenAny(running.Append(Task.Delay(250, stoppingToken)));
                    continue;
                }
                DeliveryOptions options;
                try
                {
                    options = await settings.GetDeliveryOptionsAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogError(exception, "Unable to read delivery settings; using configured defaults for this poll.");
                    options = deliveryDefaults.Value;
                }
                IReadOnlyList<DeliveryLease> jobs;
                var observedVersion = deliveryWake?.Version ?? 0;
                var permits = new List<IDisposable>();
                try
                {
                    for (var index = 0; index < Math.Max(1, options.BatchSize); index++)
                    {
                        var permit = _deliveryLimit.TryAcquire();
                        if (permit is null) break;
                        permits.Add(permit);
                    }
                    if (permits.Count == 0) continue;
                    jobs = await queue.LeaseAsync(
                        _owner,
                        permits.Count,
                        TimeSpan.FromSeconds(options.LeaseSeconds),
                        stoppingToken);
                }
                catch (Exception exception)
                {
                    foreach (var permit in permits) permit.Dispose();
                    if (stoppingToken.IsCancellationRequested) break;
                    logger.LogError(exception, "Unable to lease delivery jobs.");
                    await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds), stoppingToken);
                    continue;
                }
                foreach (var permit in permits.Skip(jobs.Count)) permit.Dispose();

                if (jobs.Count == 0)
                {
                    if (deliveryWake is null)
                        await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds), stoppingToken);
                    else
                        await deliveryWake.WaitForChangeAsync(observedVersion,
                            TimeSpan.FromSeconds(options.PollIntervalSeconds), stoppingToken);
                    continue;
                }

                logger.LogInformation(
                    "Delivery worker leased {Count} job(s).",
                    jobs.Count);
                var batches = new Dictionary<long, DeliveryBatch>();
                if (transport is IBatchOutboundTransport batchTransport)
                {
                    foreach (var group in jobs.GroupBy(x => (x.Job.MessageId, x.Job.Sender, x.Job.RouteDomainId,
                        x.Job.OriginRuleId, x.Job.ForwardDepth, Domain: RecipientDomain(x.Job.Recipient))))
                    {
                        var members = group.ToArray();
                        if (members.Length < 2) continue;
                        var batch = new DeliveryBatch(members.Length, batchTransport, contentStore, stoppingToken);
                        foreach (var member in members) batches[member.Id] = batch;
                    }
                }
                for (var index = 0; index < jobs.Count; index++)
                    running.Add(ProcessLimitedAsync(jobs[index], options, permits[index], stoppingToken, batches.GetValueOrDefault(jobs[index].Id)));
            }
        }
        finally
        {
            resources?.SetServiceState("worker", "stopped");
            await Task.WhenAll(running);
        }
    }

    private async Task ProcessLimitedAsync(DeliveryLease lease, DeliveryOptions options, IDisposable permit, CancellationToken token, DeliveryBatch? batch = null)
    {
        using (permit)
        {
            using var performance = PerformanceTelemetry.Operation("worker", "delivery.attempt", lease.Job.SourceTraceId ?? lease.Job.Message.SourceTraceId);
            PerformanceTelemetry.Resource(lease.Job.Message.Id, lease.Job.Id, lease.Job.Attempts);
            if (performance is not null)
            {
                performance.SetQueueTimes(lease.QueueWaitMilliseconds, lease.RetryBackoffMilliseconds);
            }
            try { await ProcessAsync(lease, options, token, batch); }
            catch (OperationCanceledException error) when (token.IsCancellationRequested) { performance?.Fail(error); }
            catch (Exception error) { performance?.Fail(error); logger.LogError(error, "Delivery task {JobId} failed without stopping the worker.", lease.Id); }
            finally { batch?.Skip(lease.Id); }
        }
    }

    internal async ValueTask ProcessAsync(
        DeliveryLease lease,
        DeliveryOptions options,
        CancellationToken cancellationToken,
        DeliveryBatch? batch = null)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var job = lease.Job;
        var recovered = _receipts is not null && lease.Attempt > 1
            ? await _receipts.ReadAsync(job, cancellationToken) : null;
        if (recovered is null && options.RetryLifetimeHours > 0 &&
            DateTimeOffset.UtcNow >= job.CreatedAt.AddHours(Math.Min(options.RetryLifetimeHours, 8760)))
        {
            await queue.CompleteAsync(lease, DeliveryResult.Temporary("451 4.4.7 Delivery retry lifetime expired."), cancellationToken);
            return;
        }
        using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var leaseLost = 0;
        var renewal = RenewLeaseAsync(
            lease,
            TimeSpan.FromSeconds(options.LeaseSeconds),
            attemptCancellation,
            () => Interlocked.Exchange(ref leaseLost, 1));
        try
        {
            DeliveryResult result;
            try
            {
                if (recovered is not null)
                {
                    batch?.Skip(job.Id);
                    logger.LogWarning("Recovering SMTP acceptance for job {JobId} without resending, attempt={Attempt}.", job.Id, lease.Attempt);
                    result = recovered;
                }
                else
                {
                    logger.LogInformation(
                        "Direct MX delivery job {JobId} started: sender={Sender}, recipient={Recipient}, attempt={Attempt}.",
                        job.Id,
                        job.Sender,
                        job.Recipient,
                        job.Attempts);
                    var decision = await pipeline.OnDeliveryAsync(
                        new DeliveryContext(job.Id, job.Sender, job.Recipient, job.Attempts),
                        attemptCancellation.Token);
                    if (decision.Kind != PluginDecisionKind.Continue)
                    {
                        batch?.Skip(job.Id);
                        // 投递插件在真正连接远端前运行，可用于合规拦截、维护窗口暂停或自定义路由禁用。
                        logger.LogInformation(
                            "Delivery job {JobId} was handled by plugin policy: decision={Decision}, message={Message}.",
                            job.Id,
                            decision.Kind,
                            decision.Message ?? string.Empty);
                        result = decision.Kind == PluginDecisionKind.Defer
                            ? DeliveryResult.Temporary(decision.Message ?? "Deferred by delivery policy.")
                            : DeliveryResult.Permanent(decision.Message ?? "Rejected by delivery policy.");
                    }
                    else
                    {
                        // 传输实现只负责一次投递尝试；成功/失败、退避和退信由队列和 Worker 统一处理。
                        if (batch is not null) result = await batch.DeliverAsync(job, attemptCancellation.Token);
                        else
                        {
                            var content = await contentStore.OpenReadAsync(job.Message.ContentKey, attemptCancellation.Token);
                            try
                            {
                                attemptCancellation.Token.ThrowIfCancellationRequested();
                                result = await transport.DeliverAsync(job, content, attemptCancellation.Token);
                            }
                            finally
                            {
                                try { await content.DisposeAsync(); }
                                catch (Exception error) { logger.LogWarning(error, "Closing delivery content failed for job {JobId}.", job.Id); }
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (Volatile.Read(ref leaseLost) == 1 && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Delivery job {JobId} stopped because its lease was lost.", job.Id);
                attemptCancellation.Cancel();
                await renewal;
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Unexpected failure processing delivery job {JobId}.", job.Id);
                result = DeliveryResult.Temporary(exception.Message);
            }

            DeliveryCompletion completion;
            if (!result.Succeeded) PerformanceTelemetry.Status("error");
            if (Volatile.Read(ref leaseLost) == 1 && !result.Succeeded) return;
            try
            {
                if (result.Succeeded)
                    completion = await CommitAcceptedAsync(lease, result, recovered is not null, () => Volatile.Read(ref leaseLost) == 1);
                else if (result.Diagnostic?.FailureCategory == "smtp-ambiguous")
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    completion = await queue.CompleteAsync(lease, result, timeout.Token);
                }
                else completion = await queue.CompleteAsync(lease, result, attemptCancellation.Token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Unable to complete delivery job {JobId}; the lease will be allowed to expire.", job.Id);
                attemptCancellation.Cancel();
                await renewal;
                return;
            }
            attemptCancellation.Cancel();
            await renewal;
            if (!completion.Applied) return;
            if (result.Succeeded) resources?.Telemetry.RecordCompletion(false, stopwatch.Elapsed);
            try
            {
                await pipeline.OnDeliveryCompletedAsync(
                    new DeliveryCompletedContext(
                        job.Id,
                        job.Sender,
                        job.Recipient,
                        job.Attempts,
                        result.Succeeded,
                        result.PermanentFailure,
                        result.Response,
                        result.RemoteHost),
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Delivery completion plugin failed for job {JobId}.", job.Id);
            }
            if (result.Succeeded)
            {
                logger.LogInformation(
                    "Delivery job {JobId} succeeded: recipient={Recipient}, remoteHost={RemoteHost}, response={Response}.",
                    job.Id,
                    job.Recipient,
                    result.RemoteHost ?? string.Empty,
                    result.Response);
            }
            else
            {
                logger.LogInformation(
                    "Delivery job {JobId} did not succeed: recipient={Recipient}, permanentFailure={PermanentFailure}, response={Response}.",
                    job.Id,
                    job.Recipient,
                    result.PermanentFailure,
                    result.Response);
            }
        }
        finally
        {
            attemptCancellation.Cancel();
            await renewal;
        }
    }

    private async Task<DeliveryCompletion> CommitAcceptedAsync(DeliveryLease lease, DeliveryResult result, bool recovered, Func<bool> leaseLost)
    {
        // A shutdown or renewal failure after the final SMTP reply must not discard acceptance.
        // CompleteAsync still fences each write by owner, attempt and expiry.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var saved = recovered;
        for (var retry = 0; ; retry++)
        {
            if (!saved && _receipts is not null)
            {
                try
                {
                    using var write = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _receipts.SaveAsync(lease.Job, result, write.Token);
                    saved = true;
                }
                catch (Exception error)
                {
                    logger.LogError(error, "Could not persist SMTP acceptance receipt for job {JobId}.", lease.Id);
                }
            }
            DeliveryCompletion completion;
            if (leaseLost())
            {
                logger.LogWarning("SMTP accepted job {JobId} after lease loss. Receipt saved={Saved}.", lease.Id, saved);
                return new DeliveryCompletion(false, null, false);
            }
            try
            {
                completion = await queue.CompleteAsync(lease, result, timeout.Token);
            }
            catch (Exception error)
            {
                if (retry >= 3 || timeout.IsCancellationRequested)
                {
                    logger.LogCritical(error, "SMTP accepted job {JobId} but completion failed. Receipt saved={Saved}.", lease.Id, saved);
                    throw;
                }
                logger.LogWarning(error, "SMTP accepted job {JobId}. Retrying database completion only, retry={Retry}.", lease.Id, retry + 1);
                await Task.Delay(TimeSpan.FromMilliseconds(100 << retry), timeout.Token);
                continue;
            }
            if (!completion.Applied)
                logger.LogWarning("SMTP accepted job {JobId} but lease no longer applies. Receipt saved={Saved}.", lease.Id, saved);
            else if (saved)
            {
                try { _receipts!.Remove(lease.Job); }
                catch (Exception error) { logger.LogWarning(error, "Failed to remove committed receipt for job {JobId}.", lease.Id); }
            }
            return completion;
        }
    }

    private static string RecipientDomain(string recipient)
    {
        var at = recipient.LastIndexOf('@');
        return at < 0 ? recipient : recipient[(at + 1)..].TrimEnd('.').ToLowerInvariant();
    }

    // Each member keeps its own plugin decision, lease renewal, completion and bounce.
    // Only members which pass policy join the shared SMTP transaction.
    internal sealed class DeliveryBatch(int count, IBatchOutboundTransport transport, IMessageContentStore store, CancellationToken stoppingToken)
    {
        private readonly object _gate = new();
        private readonly HashSet<long> _arrived = [];
        private readonly List<(DeliveryJob Job, CancellationToken Token)> _ready = [];
        private readonly TaskCompletionSource<IReadOnlyDictionary<long, DeliveryResult>> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Skip(long id) => Arrive(id, null, default);
        public async Task<DeliveryResult> DeliverAsync(DeliveryJob job, CancellationToken token)
        {
            Arrive(job.Id, job, token);
            // After SMTP starts even a lost member may have a confirmed acceptance to journal.
            var results = await _completed.Task;
            if (results.TryGetValue(job.Id, out var result)) return result;
            token.ThrowIfCancellationRequested();
            return DeliveryResult.Temporary("SMTP result missing.", diagnostic: new DeliveryDiagnostic("SMTP", FailureCategory: "smtp-ambiguous"));
        }
        private void Arrive(long id, DeliveryJob? job, CancellationToken token)
        {
            bool start;
            lock (_gate)
            {
                if (!_arrived.Add(id)) return;
                if (job is not null) _ready.Add((job, token));
                start = _arrived.Count == count;
            }
            if (start) _ = SendAsync();
        }
        private async Task SendAsync()
        {
            if (_ready.All(x => x.Token.IsCancellationRequested)) { _completed.TrySetResult(new Dictionary<long, DeliveryResult>()); return; }
            try
            {
                await using var content = await store.OpenReadAsync(_ready[0].Job.Message.ContentKey, stoppingToken);
                stoppingToken.ThrowIfCancellationRequested();
                var jobs = _ready.Where(x => !x.Token.IsCancellationRequested).Select(x => x.Job).ToArray();
                var tokens = _ready.ToDictionary(x => x.Job.Id, x => x.Token);
                _completed.TrySetResult(jobs.Length == 0 ? new Dictionary<long, DeliveryResult>() :
                    transport is ILeaseAwareBatchTransport aware
                        ? await aware.DeliverBatchAsync(jobs, content, id => !tokens[id].IsCancellationRequested, stoppingToken)
                        : await transport.DeliverBatchAsync(jobs, content, stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { _completed.TrySetCanceled(stoppingToken); }
            catch (Exception error)
            {
                _completed.TrySetResult(_ready.ToDictionary(x => x.Job.Id, _ => DeliveryResult.Temporary(error.Message)));
            }
        }
    }

    private async Task RenewLeaseAsync(
        DeliveryLease lease,
        TimeSpan duration,
        CancellationTokenSource attemptCancellation,
        Action markLost)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(0.1, duration.TotalSeconds / 3));
        try
        {
            while (!attemptCancellation.IsCancellationRequested)
            {
                await Task.Delay(interval, attemptCancellation.Token);
                if (!await queue.RenewAsync(lease, duration, attemptCancellation.Token))
                {
                    markLost();
                    logger.LogWarning("Delivery job {JobId} lost its lease during renewal.", lease.Job.Id);
                    attemptCancellation.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (attemptCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            markLost();
            logger.LogError(exception, "Delivery job {JobId} lease renewal failed.", lease.Job.Id);
            attemptCancellation.Cancel();
        }
    }
}
