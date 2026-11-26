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
                    LIMIT {count}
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
                    LIMIT {count}
                    """)
                .Include(x => x.Message)
                .ToListAsync(cancellationToken),
            _ => throw new ArgumentOutOfRangeException()
        };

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

    public async Task<DeliveryCompletion> CompleteAsync(
        DeliveryLease lease,
        DeliveryResult result,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var completionTime = DateTimeOffset.UtcNow;
        var job = await db.DeliveryJobs.SingleOrDefaultAsync(x => x.Id == lease.Job.Id
            && x.Status == DeliveryStatus.Processing
            && x.LeaseOwner == lease.Owner
            && x.Attempts == lease.Attempt && x.LeaseUntil > completionTime, cancellationToken);
        if (job is null)
        {
            logger.LogWarning(
                "Delivery job {JobId} completion was ignored because owner={Owner}, attempt={Attempt} no longer holds the lease.",
                lease.Job.Id, lease.Owner, lease.Attempt);
            return new DeliveryCompletion(false, null, false);
        }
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
        db.DeliveryAttempts.Add(attempt);

        job.LeaseOwner = null;
        job.LeaseUntil = null;
        job.LastError = result.Succeeded ? null : safeResponse;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        var options = await settings.GetDeliveryOptionsAsync(cancellationToken);
        if (result.Succeeded)
        {
            job.Status = DeliveryStatus.Delivered;
        }
        else if (result.PermanentFailure || job.Attempts >= options.MaximumAttempts)
        {
            job.Status = DeliveryStatus.Failed;
        }
        else
        {
            job.Status = DeliveryStatus.Deferred;
            // 指数退避上限 6 小时，避免持续失败的任务压垮远端或本机 DNS/SMTP 资源。
            var jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
            var delayMinutes = Math.Min(Math.Pow(2, Math.Max(0, job.Attempts - 1)) * jitter, 360);
            job.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(delayMinutes);
            // MySQL's DATETIME schedule has whole-second precision. Record the same instant in the local attempt log.
            if (_provider == DatabaseProvider.MySql)
                job.NextAttemptAt = DateTimeOffset.FromUnixTimeSeconds(job.NextAttemptAt.ToUnixTimeSeconds());
            attempt.NextRetryAt = job.NextAttemptAt;
        }

        var completionStatus = job.Status;
        if (db.Database.IsRelational())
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
            if (applied == 0) return new DeliveryCompletion(false, null, false);
            // ExecuteUpdate bypasses tracked values. Accept this successful guarded write
            // before marking unchanged; otherwise EF restores the original Processing state.
            var entry = db.Entry(job);
            entry.OriginalValues.SetValues(job);
            entry.State = EntityState.Unchanged;
        }
        if (lease.Job.Message?.SourceType == DomainProbeService.SourceType)
            await DomainProbeService.RecordOutboundAsync(db, job, diagnostic, result.RemoteHost, safeResponse, cancellationToken);
        else if (completionStatus == DeliveryStatus.Failed && !string.IsNullOrWhiteSpace(job.Sender))
        {
            db.BounceNotifications.Add(new BounceNotification
            {
                JobId = job.Id, DeliveryAttempt = job.Attempts, Sender = job.Sender, Recipient = job.Recipient,
                Reason = safeResponse ?? string.Empty, Kind = DeliveryNotificationService.SelectKind(result.PermanentFailure, diagnostic?.EnhancedStatusCode)
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        logger.LogInformation(
            "Delivery job {JobId} completed: status={Status}, succeeded={Succeeded}, permanentFailure={PermanentFailure}, attempts={Attempts}, nextAttemptAt={NextAttemptAt}, remoteHost={RemoteHost}, response={Response}.",
            job.Id,
            completionStatus,
            result.Succeeded,
            result.PermanentFailure,
            job.Attempts,
            job.NextAttemptAt,
            result.RemoteHost ?? string.Empty,
            safeResponse);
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
