using System.Data;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MailServer.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;

namespace MailServer.Infrastructure;

public sealed partial class AdminApplicationService
{
    public async Task<IReadOnlyList<DeliveryJob>> GetDeliveryJobsAsync(
        DeliveryStatus? status,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.DeliveryJobs.AsNoTracking();
        if (status is not null) query = query.Where(x => x.Status == status);
        var jobs = await query.OrderByDescending(x => x.UpdatedAt).Take(200).ToListAsync(cancellationToken);
        foreach (var job in jobs) job.LastError = DeliverySessionSummary.SanitizeResponse(job.LastError);
        return jobs;
    }

    public async Task<IReadOnlyList<DeliveryAttemptDetail>> GetDeliveryAttemptsAsync(
        Guid deliveryJobId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.DeliveryJobs.AsNoTracking().AnyAsync(x => x.Id == deliveryJobId, cancellationToken))
            throw new KeyNotFoundException("Delivery job not found.");
        var attempts = await db.DeliveryAttempts.AsNoTracking()
            .Where(x => x.DeliveryJobId == deliveryJobId)
            .OrderByDescending(x => x.AttemptNumber)
            .Select(x => new DeliveryAttemptDetail(
                x.Id, x.AttemptNumber, x.Succeeded, x.PermanentFailure, x.Stage,
                x.RemoteHost, x.RemoteAddress, x.SmtpStatusCode, x.EnhancedStatusCode,
                x.TlsProtocol, x.TlsCipherSuite, x.DurationMilliseconds, x.FailureCategory,
                x.NextRetryAt, x.Response, x.SessionSummary, x.CreatedAt))
            .ToListAsync(cancellationToken);
        // 旧版本保存的摘要也必须在 API 边界脱敏，避免升级后继续泄露历史数据。
        return attempts.Select(attempt => attempt with
        {
            Response = DeliverySessionSummary.SanitizeResponse(attempt.Response),
            SessionSummary = DeliverySessionSummary.Sanitize(attempt.SessionSummary)
        }).ToArray();
    }

    public async Task<PagedResult<DeliveryJobView>> SearchDeliveryJobsAsync(
        string? search,
        DeliveryStatus? status,
        DeliveryJobScope scope,
        int page,
        int pageSize,
        CancellationToken cancellationToken,
        Guid? routeDomainId = null)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var normalizedSearch = NullIfWhiteSpace(search);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.DeliveryJobs.AsNoTracking();
        if (routeDomainId is not null) query = query.Where(x => x.RouteDomainId == routeDomainId);
        query = scope switch
        {
            DeliveryJobScope.Active => query.Where(x => x.Status != DeliveryStatus.Delivered),
            DeliveryJobScope.History => query.Where(x => x.Status == DeliveryStatus.Delivered),
            DeliveryJobScope.Failed => query.Where(x => x.Status == DeliveryStatus.Failed),
            _ => query
        };
        if (status is not null) query = query.Where(x => x.Status == status);
        if (normalizedSearch is not null)
        {
            var headerId = normalizedSearch.StartsWith("Message-ID:", StringComparison.OrdinalIgnoreCase)
                ? normalizedSearch[11..].Trim() : normalizedSearch;
            headerId = headerId.Trim('<', '>');
            var trace = long.TryParse(headerId, out var number) ? number : -1;
            var hasGuid = Guid.TryParse(headerId, out var guid);
            query = query.Where(x =>
                x.Message.TraceId == trace
                || (hasGuid && (x.Id == guid || x.MessageId == guid))
                || (headerId != "" && x.Message.InternetMessageId != null &&
                    (x.Message.InternetMessageId == headerId || x.Message.InternetMessageId.StartsWith(headerId + "@")))
                || x.Sender.Contains(normalizedSearch)
                || x.Recipient.Contains(normalizedSearch)
                || (x.LastError != null && x.LastError.Contains(normalizedSearch)));
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new DeliveryJobView(
                x.Id,
                x.Sender,
                x.Recipient,
                x.Status,
                x.Attempts,
                x.NextAttemptAt,
                x.LastError,
                x.CreatedAt,
                x.UpdatedAt, x.Message.TraceId, x.Message.InternetMessageId))
            .ToListAsync(cancellationToken);
        return new PagedResult<DeliveryJobView>(rows.Select(row => row with
        {
            LastError = DeliverySessionSummary.SanitizeResponse(row.LastError)
        }).ToArray(), page, pageSize, total);
    }

    public async Task<DeliveryQueueSummary> GetDeliveryQueueSummaryAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var since = DateTimeOffset.UtcNow.AddHours(-24);
        return new DeliveryQueueSummary(
            await db.DeliveryJobs.CountAsync(x => x.Status == DeliveryStatus.Pending, cancellationToken),
            await db.DeliveryJobs.CountAsync(x => x.Status == DeliveryStatus.Processing, cancellationToken),
            await db.DeliveryJobs.CountAsync(x => x.Status == DeliveryStatus.Deferred, cancellationToken),
            await db.DeliveryJobs.CountAsync(x => x.Status == DeliveryStatus.Failed, cancellationToken),
            await db.DeliveryJobs.CountAsync(x => x.Status == DeliveryStatus.Delivered && x.UpdatedAt >= since, cancellationToken),
            await db.DeliveryJobs.CountAsync(x => x.Status == DeliveryStatus.Failed && x.UpdatedAt >= since, cancellationToken),
            await db.DeliveryAttempts.Where(x => x.CreatedAt >= since)
                .AverageAsync(x => (double?)x.DurationMilliseconds, cancellationToken) ?? 0);
    }

    public async Task<PagedResult<TlsReportDeliveryView>> SearchTlsReportDeliveriesAsync(
        string? search,
        TlsReportDeliveryStatusFilter status,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var normalizedSearch = NullIfWhiteSpace(search);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.TlsReportDeliveries.AsNoTracking();
        if (normalizedSearch is not null)
        {
            query = query.Where(x => x.PolicyDomain.Contains(normalizedSearch)
                || x.ReportUri.Contains(normalizedSearch)
                || (x.LastError != null && x.LastError.Contains(normalizedSearch)));
        }

        query = status switch
        {
            TlsReportDeliveryStatusFilter.Pending => query.Where(x => x.CompletedAt == null && x.Attempts == 0),
            TlsReportDeliveryStatusFilter.Retrying => query.Where(x => x.CompletedAt == null && x.Attempts > 0 && x.Attempts < 5),
            TlsReportDeliveryStatusFilter.Failed => query.Where(x => x.CompletedAt == null && x.Attempts >= 5),
            TlsReportDeliveryStatusFilter.Completed => query.Where(x => x.CompletedAt != null),
            _ => query
        };

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.PeriodEnd)
            .ThenBy(x => x.PolicyDomain)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new TlsReportDeliveryView(
                x.Id,
                x.PolicyDomain,
                x.ReportUri,
                x.PeriodStart,
                x.PeriodEnd,
                x.CompletedAt != null
                    ? TlsReportDeliveryStatus.Completed
                    : x.Attempts >= 5
                        ? TlsReportDeliveryStatus.Failed
                        : x.Attempts > 0
                            ? TlsReportDeliveryStatus.Retrying
                            : TlsReportDeliveryStatus.Pending,
                x.Attempts,
                x.NextAttemptAt,
                x.CompletedAt,
                x.LastError))
            .ToListAsync(cancellationToken);
        return new PagedResult<TlsReportDeliveryView>(rows, page, pageSize, total);
    }

    public async Task<TlsReportDeliveryDetail> GetTlsReportDeliveryAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var report = await db.TlsReportDeliveries.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("TLS report delivery not found.");
        return new TlsReportDeliveryDetail(
            report.Id,
            report.PolicyDomain,
            report.ReportUri,
            report.PeriodStart,
            report.PeriodEnd,
            GetTlsReportStatus(report),
            report.Attempts,
            report.NextAttemptAt,
            report.CompletedAt,
            report.LastError,
            report.ReportJson);
    }

    public async Task<TlsReportRetryResult> RetryTlsReportDeliveryAsync(
        Guid id,
        string? idempotencyKey,
        string actor,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(idempotencyKey, out var key))
            throw new FormatException("TLS report retry requires a UUID Idempotency-Key header.");
        var normalizedKey = key.ToString("N");
        var resource = $"tls-report:{id}";
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (await db.AuditRecords.AsNoTracking().AnyAsync(x => x.Action == "tls-report.retry"
            && x.Resource == resource && x.RequestId == normalizedKey, cancellationToken))
            return new TlsReportRetryResult(false, true);

        var now = DateTimeOffset.UtcNow;
        if (!db.Database.IsRelational())
        {
            var report = await db.TlsReportDeliveries.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
                ?? throw new KeyNotFoundException("TLS report delivery not found.");
            if (report.LastManualRetryKey == normalizedKey) return new TlsReportRetryResult(false, true);
            if (report.CompletedAt is not null || report.LeaseUntil > now)
                throw new InvalidOperationException("Completed or actively sending TLS reports cannot be retried.");
            if (report.Attempts == 0 || report.Attempts < 5 && report.NextAttemptAt <= now)
                return new TlsReportRetryResult(false, false);
            report.Attempts = 0;
            report.NextAttemptAt = now;
            report.LastError = null;
            report.LastManualRetryKey = normalizedKey;
            AddAudit(db, actor, "tls-report.retry", resource, report.PolicyDomain, normalizedKey);
            await db.SaveChangesAsync(cancellationToken);
            return new TlsReportRetryResult(true, false);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var changed = await db.TlsReportDeliveries
            .Where(x => x.Id == id && x.CompletedAt == null
                && (x.LeaseUntil == null || x.LeaseUntil <= now)
                && x.LastManualRetryKey != normalizedKey
                && (x.Attempts >= 5 || x.Attempts > 0 && x.NextAttemptAt > now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Attempts, 0)
                .SetProperty(x => x.NextAttemptAt, now)
                .SetProperty(x => x.LastError, (string?)null)
                .SetProperty(x => x.LastManualRetryKey, normalizedKey), cancellationToken);
        var current = await db.TlsReportDeliveries.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new { x.PolicyDomain, x.CompletedAt, x.LeaseUntil, x.LastManualRetryKey })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("TLS report delivery not found.");
        if (changed == 0)
        {
            if (current.LastManualRetryKey == normalizedKey) return new TlsReportRetryResult(false, true);
            if (current.CompletedAt is not null || current.LeaseUntil > now)
                throw new InvalidOperationException("Completed or actively sending TLS reports cannot be retried.");
            return new TlsReportRetryResult(false, false);
        }
        AddAudit(db, actor, "tls-report.retry", resource, current.PolicyDomain, normalizedKey);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TlsReportRetryResult(true, false);
    }

    private static TlsReportDeliveryStatus GetTlsReportStatus(TlsReportDelivery report) =>
        report.CompletedAt is not null
            ? TlsReportDeliveryStatus.Completed
            : report.Attempts >= 5
                ? TlsReportDeliveryStatus.Failed
                : report.Attempts > 0
                    ? TlsReportDeliveryStatus.Retrying
                    : TlsReportDeliveryStatus.Pending;

    public async Task<DeliveryRawMessageView> GetDeliveryRawMessageAsync(
        Guid id,
        CancellationToken cancellationToken,
        Guid? routeDomainId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.DeliveryJobs.AsNoTracking()
            .Include(x => x.Message)
            .SingleOrDefaultAsync(
                x => x.Id == id && (routeDomainId == null || x.RouteDomainId == routeDomainId),
                cancellationToken)
            ?? throw new KeyNotFoundException("Delivery job not found.");

        try
        {
            await using var content = await contentStore.OpenReadAsync(job.Message.ContentKey, cancellationToken);
            using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var raw = await reader.ReadToEndAsync(cancellationToken);
            return new DeliveryRawMessageView(
                job.Id,
                $"delivery-{job.Id:N}.eml",
                raw);
        }
        catch (FileNotFoundException exception)
        {
            throw new FileNotFoundException("Original message content was not found or has been cleaned up.", exception);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new FileNotFoundException("Original message content was not found or has been cleaned up.", exception);
        }
    }

    public async Task<DeliveryRawMessageView> GetDeliveryMessageHeadersAsync(
        Guid id,
        CancellationToken cancellationToken,
        Guid? routeDomainId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.DeliveryJobs.AsNoTracking()
            .Include(x => x.Message)
            .SingleOrDefaultAsync(
                x => x.Id == id && (routeDomainId == null || x.RouteDomainId == routeDomainId),
                cancellationToken)
            ?? throw new KeyNotFoundException("Delivery job not found.");

        try
        {
            await using var content = await contentStore.OpenReadAsync(job.Message.ContentKey, cancellationToken);
            var headers = await ReadMessageHeadersAsync(content, cancellationToken);
            return new DeliveryRawMessageView(
                job.Id,
                $"delivery-{job.Id:N}-headers.txt",
                headers);
        }
        catch (FileNotFoundException exception)
        {
            throw new FileNotFoundException("Original message content was not found or has been cleaned up.", exception);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new FileNotFoundException("Original message content was not found or has been cleaned up.", exception);
        }
    }

    public async Task<DeliveryMessageDownloadView> OpenDeliveryMessageDownloadAsync(
        Guid id,
        CancellationToken cancellationToken,
        Guid? routeDomainId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.DeliveryJobs.AsNoTracking()
            .Include(x => x.Message)
            .SingleOrDefaultAsync(
                x => x.Id == id && (routeDomainId == null || x.RouteDomainId == routeDomainId),
                cancellationToken)
            ?? throw new KeyNotFoundException("Delivery job not found.");

        try
        {
            var content = await contentStore.OpenReadAsync(job.Message.ContentKey, cancellationToken);
            return new DeliveryMessageDownloadView(job.Id, $"delivery-{job.Id:N}.eml", content);
        }
        catch (FileNotFoundException exception)
        {
            throw new FileNotFoundException("Original message content was not found or has been cleaned up.", exception);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new FileNotFoundException("Original message content was not found or has been cleaned up.", exception);
        }
    }

    internal static async Task<string> ReadMessageHeadersAsync(Stream content, CancellationToken cancellationToken)
    {
        const int maximumHeaderLength = 256 * 1024;
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[4096];
        var headers = new StringBuilder();
        var line = new StringBuilder();

        while (headers.Length + line.Length < maximumHeaderLength)
        {
            var remaining = maximumHeaderLength - headers.Length - line.Length;
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read == 0)
            {
                AppendHeaderLine();
                break;
            }

            foreach (var ch in buffer.AsSpan(0, read))
            {
                if (ch != '\n') line.Append(ch);
                else if (!AppendHeaderLine()) return headers.ToString().TrimEnd('\r', '\n');
            }
        }
        return headers.ToString().TrimEnd('\r', '\n');

        bool AppendHeaderLine()
        {
            var value = line.ToString().TrimEnd('\r');
            line.Clear();
            if (value.Length == 0) return false;
            if (value[0] is ' ' or '\t')
            {
                if (headers.Length == 0) return false;
            }
            else
            {
                var colon = value.IndexOf(':');
                if (colon < 1 || value.AsSpan(0, colon).ContainsAnyExceptInRange('!', '~')) return false;
            }
            headers.Append(value).Append("\r\n");
            return true;
        }
    }

    public async Task RetryDeliveryAsync(
        Guid id,
        string actor,
        CancellationToken cancellationToken,
        Guid? routeDomainId = null,
        int? expectedAttempts = null)
    {
        if (routeDomainId is not null)
        {
            await EnsureDeliveryBelongsToDomainAsync(id, routeDomainId.Value, cancellationToken);
        }

        await deliveryQueue.RetryNowAsync(id, cancellationToken, expectedAttempts);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        AddAudit(db, actor, "queue.retry", $"delivery:{id}", null);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteDeliveryAsync(
        Guid id,
        string actor,
        CancellationToken cancellationToken,
        Guid? routeDomainId = null)
    {
        string contentKey;
        Guid messageId;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var job = await db.DeliveryJobs.Include(x => x.Message)
                .SingleOrDefaultAsync(
                    x => x.Id == id && (routeDomainId == null || x.RouteDomainId == routeDomainId),
                    cancellationToken)
                ?? throw new KeyNotFoundException("Delivery job not found.");
            contentKey = job.Message.ContentKey;
            messageId = job.MessageId;
            if (!db.Database.IsRelational())
            {
                if (job.Status == DeliveryStatus.Processing || job.LeaseOwner is not null)
                    throw new DeliveryStateConflictException("A job held by a delivery worker cannot be deleted.");
                db.DeliveryJobs.Remove(job);
            }
            else
            {
                var deleted = await db.DeliveryJobs
                    .Where(x => x.Id == id && x.Status != DeliveryStatus.Processing && x.LeaseOwner == null)
                    .ExecuteDeleteAsync(cancellationToken);
                if (deleted == 0)
                    throw new DeliveryStateConflictException("A job held by a delivery worker cannot be deleted.");
                db.Entry(job).State = EntityState.Detached;
            }
            AddAudit(db, actor, "queue.delete", $"delivery:{id}", job.Recipient);
            await db.SaveChangesAsync(cancellationToken);

            var stillReferenced = await db.DeliveryJobs.AnyAsync(x => x.MessageId == messageId, cancellationToken)
                                  || await db.MailboxMessages.AnyAsync(x => x.MessageId == messageId, cancellationToken)
                                  || await db.SentCopyJobs.AnyAsync(x => x.MessageId == messageId, cancellationToken);
            if (!stillReferenced)
            {
                var message = await db.Messages.SingleOrDefaultAsync(x => x.Id == messageId, cancellationToken);
                if (message is not null)
                {
                    db.Messages.Remove(message);
                    await db.SaveChangesAsync(cancellationToken);
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }

        await contentStore.DeleteIfUnreferencedAsync(contentKey, cancellationToken);
    }

    public async Task<DeliveryBatchResult> BatchRetryDeliveriesAsync(
        IReadOnlyList<Guid> ids, string actor, CancellationToken cancellationToken, Guid? routeDomainId = null,
        IReadOnlyDictionary<Guid, int>? expectedAttempts = null) =>
        await BatchDeliveriesAsync(ids, actor, "retry", routeDomainId, cancellationToken, expectedAttempts);

    public async Task<DeliveryBatchResult> BatchDeleteDeliveriesAsync(
        IReadOnlyList<Guid> ids, string actor, CancellationToken cancellationToken, Guid? routeDomainId = null) =>
        await BatchDeliveriesAsync(ids, actor, "delete", routeDomainId, cancellationToken, null);

    private async Task<DeliveryBatchResult> BatchDeliveriesAsync(
        IReadOnlyList<Guid> ids, string actor, string operation, Guid? routeDomainId, CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, int>? expectedAttempts)
    {
        if (ids is null || ids.Count is < 1 or > 100 || ids.Any(x => x == Guid.Empty) || ids.Distinct().Count() != ids.Count)
            throw new ArgumentException("Provide 1 to 100 distinct, nonempty delivery IDs.", nameof(ids));
        if (expectedAttempts is not null && (expectedAttempts.Count != ids.Count
            || ids.Any(id => !expectedAttempts.TryGetValue(id, out var attempts) || attempts < 0)))
            throw new ArgumentException("Every delivery ID must have a nonnegative expected attempt count.", nameof(expectedAttempts));

        var items = new List<DeliveryBatchItemResult>(ids.Count);
        foreach (var id in ids)
        {
            try
            {
                if (operation == "retry")
                    await RetryDeliveryAsync(id, actor, cancellationToken, routeDomainId,
                        expectedAttempts is null ? null : expectedAttempts[id]);
                else
                    await DeleteDeliveryAsync(id, actor, cancellationToken, routeDomainId);
                items.Add(new DeliveryBatchItemResult(id, "Succeeded", null));
            }
            catch (KeyNotFoundException)
            {
                items.Add(new DeliveryBatchItemResult(id, "NotFound", "投递任务不存在或无权访问。"));
            }
            catch (DeliveryStateConflictException)
            {
                items.Add(new DeliveryBatchItemResult(id, "Conflict", "任务状态已变化，请刷新列表后重试。"));
            }
        }

        var succeeded = items.Count(x => x.Status == "Succeeded");
        // 审计仅保存目标 ID 的摘要，避免将收件地址或邮件内容写入批量审计。
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join(',', ids.Order()))))[..16];
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        AddAudit(db, actor, $"queue.batch-{operation}", $"delivery-batch:{digest}",
            $"total={ids.Count};succeeded={succeeded};failed={items.Count - succeeded};domain={routeDomainId}");
        await db.SaveChangesAsync(cancellationToken);
        return new DeliveryBatchResult(items, succeeded, items.Count - succeeded);
    }

    private async Task EnsureDeliveryBelongsToDomainAsync(
        Guid deliveryId,
        Guid domainId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.DeliveryJobs.AsNoTracking()
                .AnyAsync(x => x.Id == deliveryId && x.RouteDomainId == domainId, cancellationToken))
        {
            throw new KeyNotFoundException("Delivery job not found in this domain.");
        }
    }
}
