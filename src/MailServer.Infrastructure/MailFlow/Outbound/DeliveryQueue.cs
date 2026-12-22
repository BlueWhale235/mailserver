using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailServer.Infrastructure;

public sealed class DeliveryStateConflictException(string message) : InvalidOperationException(message)
{
}

/// <summary>
/// 外发队列状态机。Worker 通过租约领取任务，所有重试、完成和删除都在这里集中维护。
/// </summary>
public sealed class DeliveryQueue(
    IDbContextFactory<MailDbContext> dbFactory,
    SystemSettingsService settings,
    IOptions<DatabaseOptions> databaseOptions,
    ILogger<DeliveryQueue> logger,
    DeliveryWakeSignal? deliveryWake = null) : IDeliveryQueue
{
    private readonly DatabaseProvider _provider = databaseOptions.Value.Provider;

    public async Task<IReadOnlyList<DeliveryLease>> LeaseAsync(
        string owner,
        int count,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var nowTicks = now.UtcDateTime.Ticks;
        // MySQL 使用 SKIP LOCKED 支持多 Worker 并发抢占；SQLite 没有等价语义，只依赖事务串行化。
        if (count <= 0) return [];
        // Limit lookahead to prevent a slow domain from monopolizing a mixed queue.
        var window = count + Math.Min(32, Math.Min(count, int.MaxValue - count));
        var jobs = _provider switch
        {
            DatabaseProvider.MySql => await db.DeliveryJobs
                .FromSqlInterpolated($"""
                    SELECT * FROM delivery_jobs
                    WHERE
                        (`Status` IN ('Pending', 'Deferred')
                         OR (`Status` = 'Processing' AND `LeaseUntil` < {now}))
                        AND `NextAttemptAt` <= {now}
                    ORDER BY `NextAttemptAt`, `CreatedAt`
                    LIMIT {window}
                    FOR UPDATE SKIP LOCKED
                    """)
                .Include(x => x.Message)
                .ToListAsync(cancellationToken),
            DatabaseProvider.Sqlite => await db.DeliveryJobs
                .FromSqlInterpolated($"""
                    SELECT * FROM delivery_jobs
                    WHERE
                        ("Status" IN ('Pending', 'Deferred')
                         OR ("Status" = 'Processing' AND "LeaseUntil" < {nowTicks}))
                        AND "NextAttemptAt" <= {nowTicks}
                    ORDER BY "NextAttemptAt", "CreatedAt"
                    LIMIT {window}
                    """)
                .Include(x => x.Message)
                .ToListAsync(cancellationToken),
            _ => throw new ArgumentOutOfRangeException()
        };

        if (jobs.Count > count) jobs = FairShare(jobs, count);
        var timings = jobs.ToDictionary(job => job.Id, job => (
            Wait: (now - job.NextAttemptAt).TotalMilliseconds,
            Backoff: job.Status == DeliveryStatus.Deferred ? (job.NextAttemptAt - job.UpdatedAt).TotalMilliseconds : 0));
        foreach (var job in jobs)
        {
            // 租约过期后 Processing 任务可被其它 Worker 重新领取，用于进程崩溃后的自动恢复。
            job.Status = DeliveryStatus.Processing;
            job.LeaseOwner = owner;
            job.LeaseUntil = now.Add(duration);
            job.Attempts++;
            job.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (jobs.Count > 0)
        {
            logger.LogInformation(
                "Delivery queue leased {Count} job(s) for owner={Owner}, leaseUntil={LeaseUntil}.",
                jobs.Count,
                owner,
                now.Add(duration));
        }

        return jobs.Select(job => new DeliveryLease(job, owner, job.Attempts, job.LeaseUntil!.Value)
        {
            QueueWaitMilliseconds = timings[job.Id].Wait,
            RetryBackoffMilliseconds = timings[job.Id].Backoff
        }).ToArray();
    }

    public async Task<bool> RenewAsync(DeliveryLease lease, TimeSpan duration, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (!db.Database.IsRelational())
        {
            var tracked = await db.DeliveryJobs.SingleOrDefaultAsync(x => x.Id == lease.Job.Id, cancellationToken);
            if (tracked is null || tracked.Status != DeliveryStatus.Processing
                || tracked.LeaseOwner != lease.Owner || tracked.Attempts != lease.Attempt || tracked.LeaseUntil <= now)
                return false;
            tracked.LeaseUntil = now.Add(duration);
            tracked.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        var changed = await db.DeliveryJobs.Where(x => x.Id == lease.Job.Id
                && x.Status == DeliveryStatus.Processing
                && x.LeaseOwner == lease.Owner
                && x.Attempts == lease.Attempt && x.LeaseUntil > now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.LeaseUntil, now.Add(duration))
                .SetProperty(x => x.UpdatedAt, now), cancellationToken);
        return changed == 1;
    }

    private static bool ShouldNotify(DeliveryJob job, DeliveryStatus status, out DsnRequest request)
    {
        request = DsnRequest.Read(job.DsnOptions);
        return status switch
        {
            DeliveryStatus.Delivered => request.Wants("SUCCESS"),
            DeliveryStatus.Deferred => job.Attempts == 1 && request.Wants("DELAY"),
            DeliveryStatus.Failed => request.Wants("FAILURE"),
            _ => false
        };
    }

    internal static bool IsExhausted(DeliveryJob job, DeliveryOptions options, DateTimeOffset now) =>
        options.RetryLifetimeHours > 0
            ? now >= job.CreatedAt.AddHours(Math.Min(options.RetryLifetimeHours, 8760))
            : job.Attempts >= options.MaximumAttempts;

    internal static List<DeliveryJob> FairShare(IEnumerable<DeliveryJob> jobs, int count)
    {
        var domains = new Queue<Queue<DeliveryJob>>(jobs.GroupBy(j =>
            j.Recipient[(j.Recipient.LastIndexOf('@') + 1)..].TrimEnd('.'), StringComparer.OrdinalIgnoreCase)
            .Select(g => new Queue<DeliveryJob>(g)));
        var selected = new List<DeliveryJob>(count);
        while (selected.Count < count && domains.TryDequeue(out var group))
        {
            selected.Add(group.Dequeue());
            if (group.Count != 0) domains.Enqueue(group);
        }
        return selected;
    }

    private sealed record Pending(DeliveryLease Lease, DeliveryResult Result, CancellationToken Token)
    {
        internal readonly TaskCompletionSource<DeliveryCompletion> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly object _gate = new();
    private List<Pending>? _collecting;

    public Task<DeliveryCompletion> CompleteAsync(DeliveryLease lease, DeliveryResult result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var item = new Pending(lease, result, cancellationToken);
        lock (_gate)
        {
            var batch = _collecting ??= new(16);
            batch.Add(item);
            if (batch.Count == 1) _ = FlushAsync(batch);
            if (batch.Count == 16) _collecting = null;
        }
        return item.Done.Task;
    }

    private async Task FlushAsync(List<Pending> batch)
    {
        await Task.Delay(2).ConfigureAwait(false);
        lock (_gate)
        {
            if (ReferenceEquals(batch, _collecting)) _collecting = null;
        }
        // Accepted mail must never depend on retry configuration.
        foreach (var group in batch.GroupBy(x => x.Result.Succeeded).OrderByDescending(g => g.Key))
        {
            var members = group.OrderBy(x => x.Lease.Id).ToArray();
            if (members.Length > 1 && members.DistinctBy(x => x.Lease.Id).Count() == members.Length)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    await CommitAsync(members, timeout.Token);
                    continue;
                }
                catch (Exception error)
                {
                    logger.LogWarning(error, "Retrying {Count} delivery commits individually.", members.Length);
                }
            }
            foreach (var item in members)
            {
                try { await CommitAsync([item], item.Token); }
                catch (OperationCanceledException) when (item.Token.IsCancellationRequested) { item.Done.TrySetCanceled(item.Token); }
                catch (Exception error) { item.Done.TrySetException(error); }
            }
        }
    }

    private async Task CommitAsync(Pending[] items, CancellationToken token)
    {
        await using var db = await dbFactory.CreateDbContextAsync(token);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(token) : null;
        var now = DateTimeOffset.UtcNow;
        var jobs = await db.DeliveryJobs.WhereIdIn(x => x.Id, items.Select(i => i.Lease.Id))
            .Where(x => x.Status == DeliveryStatus.Processing && x.LeaseUntil > now)
            .ToDictionaryAsync(x => x.Id, token);
        var valid = items.Where(i => jobs.TryGetValue(i.Lease.Id, out var j) && j.Attempts == i.Lease.Attempt
            && j.LeaseOwner == i.Lease.Owner && !i.Token.IsCancellationRequested).ToArray();
        var options = valid.Length == 0 || items[0].Result.Succeeded ? null : await settings.GetDeliveryOptionsAsync(token);
        var bulk = transaction != null && valid.Length > 1 && items[0].Result.Succeeded;
        if (bulk)
        {
            foreach (var group in valid.GroupBy(x => (x.Lease.Owner, x.Lease.Attempt)))
            {
                var stamp = DateTimeOffset.UtcNow;
                var changed = await db.DeliveryJobs.WhereIdIn(x => x.Id, group.Select(i => i.Lease.Id))
                    .Where(x => x.Status == DeliveryStatus.Processing && x.LeaseOwner == group.Key.Owner &&
                        x.Attempts == group.Key.Attempt && x.LeaseUntil > stamp)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, DeliveryStatus.Delivered)
                        .SetProperty(x => x.LeaseOwner, (string?)null).SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LastError, (string?)null).SetProperty(x => x.UpdatedAt, stamp), token);
                if (changed != group.Count()) throw new DeliveryStateConflictException("Lease changed during batch commit.");
            }
            db.ChangeTracker.Clear();
        }
        var outcomes = new Dictionary<long, DeliveryCompletion>();
        foreach (var item in valid)
            outcomes[item.Lease.Id] = await ApplyAsync(db, jobs[item.Lease.Id], item.Lease, item.Result, options, now, bulk, token);
        if (valid.Length != 0) await db.SaveChangesAsync(token);
        if (transaction != null) await transaction.CommitAsync(token);
        foreach (var item in items)
        {
            if (!outcomes.TryGetValue(item.Lease.Id, out var outcome) && item.Token.IsCancellationRequested)
                item.Done.TrySetCanceled(item.Token);
            else item.Done.TrySetResult(outcome ?? new DeliveryCompletion(false, null, false));
        }
    }

    private async Task<DeliveryCompletion> ApplyAsync(MailDbContext db, DeliveryJob job, DeliveryLease lease,
        DeliveryResult result, DeliveryOptions? options, DateTimeOffset completionTime, bool bulk, CancellationToken cancellationToken)
    {
        var diagnostic = result.Diagnostic;
        var safeResponse = DeliverySessionSummary.SanitizeResponse(result.Response);
        var attempt = new DeliveryAttempt
        {
            DeliveryJobId = job.Id,
            AttemptNumber = job.Attempts,
            Succeeded = result.Succeeded,
            PermanentFailure = result.PermanentFailure,
            RemoteHost = result.RemoteHost,
            RemoteAddress = diagnostic?.RemoteAddress,
            Stage = diagnostic?.Stage ?? (result.Succeeded ? "SMTP" : "UNKNOWN"),
            SmtpStatusCode = diagnostic?.SmtpStatusCode,
            EnhancedStatusCode = diagnostic?.EnhancedStatusCode,
            TlsProtocol = diagnostic?.TlsProtocol,
            TlsCipherSuite = diagnostic?.TlsCipherSuite,
            DurationMilliseconds = diagnostic?.DurationMilliseconds ?? 0,
            FailureCategory = diagnostic?.FailureCategory,
            SessionSummary = DeliverySessionSummary.Sanitize(diagnostic?.SessionSummary),
            Response = safeResponse
        };

        job.LeaseOwner = null;
        job.LeaseUntil = null;
        job.LastError = result.Succeeded ? null : safeResponse;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        if (result.Succeeded)
        {
            job.Status = DeliveryStatus.Delivered;
        }
        else if (result.PermanentFailure || IsExhausted(job, options!, completionTime))
        {
            job.Status = DeliveryStatus.Failed;
        }
        else
        {
            job.Status = DeliveryStatus.Deferred;
            // 指数退避上限 6 小时，避免持续失败的任务压垮远端或本机 DNS/SMTP 资源。
            var jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
            var delayMinutes = Math.Min(Math.Pow(2, Math.Max(0, job.Attempts - 1)) * jitter, 360);
            job.NextAttemptAt = completionTime.AddMinutes(delayMinutes);
            if (options!.RetryLifetimeHours > 0)
            {
                var deadline = job.CreatedAt.AddHours(Math.Min(options.RetryLifetimeHours, 8760));
                if (job.NextAttemptAt > deadline) job.NextAttemptAt = deadline;
            }
            // MySQL's DATETIME schedule has whole-second precision. Record the same instant in the local attempt log.
            if (_provider == DatabaseProvider.MySql)
                job.NextAttemptAt = DateTimeOffset.FromUnixTimeSeconds(job.NextAttemptAt.ToUnixTimeSeconds());
            attempt.NextRetryAt = job.NextAttemptAt;
        }

        var completionStatus = job.Status;
        if (!bulk && db.Database.IsRelational())
        {
            // The read above is not a lock on MySQL: recheck ownership in the write itself.
            var now = DateTimeOffset.UtcNow;
            var applied = await db.DeliveryJobs.Where(x => x.Id == job.Id && x.Status == DeliveryStatus.Processing
                    && x.LeaseOwner == lease.Owner && x.Attempts == lease.Attempt && x.LeaseUntil > now)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, completionStatus)
                    .SetProperty(x => x.LeaseOwner, (string?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.LastError, job.LastError)
                    .SetProperty(x => x.UpdatedAt, job.UpdatedAt)
                    .SetProperty(x => x.NextAttemptAt, job.NextAttemptAt), cancellationToken);
            if (applied == 0)
            {
                // A later SaveChanges for a different member must never write a stale job.
                db.Entry(job).State = EntityState.Detached;
                return new DeliveryCompletion(false, null, false);
            }
            // ExecuteUpdate bypasses tracked values. Accept this successful guarded write
            // before marking unchanged; otherwise EF restores the original Processing state.
            var entry = db.Entry(job);
            entry.OriginalValues.SetValues(job);
            entry.State = EntityState.Unchanged;
        }
        db.DeliveryAttempts.Add(attempt);
        if (lease.Job.Message?.SourceType == DomainProbeService.SourceType)
            await DomainProbeService.RecordOutboundAsync(db, job, diagnostic, result.RemoteHost, safeResponse, cancellationToken);
        else if (!string.IsNullOrWhiteSpace(job.Sender) &&
            ShouldNotify(job, completionStatus, out var request))
        {
            db.BounceNotifications.Add(new BounceNotification
            {
                JobId = job.Id, DeliveryAttempt = job.Attempts, Sender = job.Sender, Recipient = job.Recipient,
                DsnOptions = (request with { ContentKey = request.Return is null ? null : lease.Job.Message?.ContentKey, Status = diagnostic?.EnhancedStatusCode }).Encode(),
                Reason = safeResponse ?? string.Empty,
                Kind = completionStatus switch
                {
                    DeliveryStatus.Delivered => DeliveryNotificationKind.Relayed,
                    DeliveryStatus.Deferred => DeliveryNotificationKind.Delayed,
                    _ => DeliveryNotificationService.SelectKind(result.PermanentFailure, diagnostic?.EnhancedStatusCode)
                }
            });
        }
        return new DeliveryCompletion(true, completionStatus, completionStatus == DeliveryStatus.Failed);
    }

    public async Task RetryNowAsync(long jobId, CancellationToken cancellationToken, int? expectedAttempts = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        // MySQL stores this schedule in whole seconds. Truncate so "now" never rounds into the future.
        var nextAttemptAt = _provider == DatabaseProvider.MySql
            ? DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds())
            : now;
        if (!db.Database.IsRelational())
        {
            // EF InMemory is used by service tests; relational providers use the guarded single-statement transition below.
            var job = await db.DeliveryJobs.SingleOrDefaultAsync(x => x.Id == jobId, cancellationToken)
                ?? throw new KeyNotFoundException("Delivery job not found.");
            if (job.Status is not (DeliveryStatus.Failed or DeliveryStatus.Deferred) || job.LeaseOwner is not null
                || expectedAttempts is not null && job.Attempts != expectedAttempts)
                throw new DeliveryStateConflictException("Only failed or deferred jobs without a worker lease can be retried.");
            job.Status = DeliveryStatus.Pending;
            job.NextAttemptAt = nextAttemptAt;
            job.LeaseUntil = null;
            job.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            deliveryWake?.Pulse();
            return;
        }
        var changed = await db.DeliveryJobs
            .Where(x => x.Id == jobId
                && (x.Status == DeliveryStatus.Failed || x.Status == DeliveryStatus.Deferred)
                && x.LeaseOwner == null
                && (expectedAttempts == null || x.Attempts == expectedAttempts))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, DeliveryStatus.Pending)
                .SetProperty(x => x.NextAttemptAt, nextAttemptAt)
                .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                .SetProperty(x => x.UpdatedAt, now), cancellationToken);
        if (changed == 0)
        {
            if (!await db.DeliveryJobs.AnyAsync(x => x.Id == jobId, cancellationToken))
                throw new KeyNotFoundException("Delivery job not found.");
            throw new DeliveryStateConflictException("Only failed or deferred jobs without a worker lease can be retried.");
        }
        logger.LogInformation("Delivery job {JobId} was reset for immediate retry.", jobId);
        deliveryWake?.Pulse();
    }

    public async Task DeleteAsync(long jobId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!db.Database.IsRelational())
        {
            var job = await db.DeliveryJobs.SingleOrDefaultAsync(x => x.Id == jobId, cancellationToken)
                ?? throw new KeyNotFoundException("Delivery job not found.");
            if (job.Status == DeliveryStatus.Processing || job.LeaseOwner is not null)
                throw new DeliveryStateConflictException("A job held by a delivery worker cannot be deleted.");
            db.DeliveryJobs.Remove(job);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        var deleted = await db.DeliveryJobs
            .Where(x => x.Id == jobId && x.Status != DeliveryStatus.Processing && x.LeaseOwner == null)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted == 0)
        {
            if (!await db.DeliveryJobs.AnyAsync(x => x.Id == jobId, cancellationToken))
                throw new KeyNotFoundException("Delivery job not found.");
            throw new DeliveryStateConflictException("A job held by a delivery worker cannot be deleted.");
        }
        logger.LogInformation("Delivery job {JobId} was deleted.", jobId);
    }
}
