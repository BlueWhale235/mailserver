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

/// <summary>
/// 管理后台首页统计视图，聚合域名、账号、队列和存储使用量。
/// </summary>
public sealed record AdminDashboard(
    int Domains,
    int Accounts,
    int Aliases,
    int PendingDeliveries,
    int FailedDeliveries,
    long StoredBytes,
    int DirectMxHealthyDomains,
    int DirectMxAttentionDomains,
    int DirectMxUncheckedDomains,
    int ExpiringCertificates,
    int DeliveredLast24Hours,
    int FailedLast24Hours,
    DateTimeOffset? OldestPendingDeliveryAt,
    DateTimeOffset GeneratedAt);

public sealed record OverviewTrafficBucket(
    DateTimeOffset From,
    DateTimeOffset To,
    int StoredMessages,
    int Delivered,
    int TemporaryFailures,
    int PermanentFailures);

public sealed record OverviewTraffic(
    int Days,
    DateTimeOffset GeneratedAt,
    long? P95DeliveryMilliseconds,
    IReadOnlyList<OverviewTrafficBucket> Buckets);

public sealed record AccountView(
    Guid Id,
    string Address,
    bool IsEnabled,
    long QuotaBytes,
    long UsedBytes,
    DateTimeOffset CreatedAt,
    int AliasCount);

public sealed record AliasView(
    Guid Id,
    string Source,
    Guid? TargetAccountId,
    string? TargetAddress,
    bool IsEnabled,
    string? LegacyDestinationAddress,
    MailAliasMode Mode,
    bool CanReceive,
    bool CanSend);
public enum ApiKeyStatusFilter
{
    Any = 0,
    Active = 1,
    Revoked = 2,
    Expired = 3
}

public enum AdminUserStatusFilter
{
    Any = 0,
    Enabled = 1,
    Disabled = 2
}

public sealed record ApiKeyView(
    Guid Id,
    string Name,
    string Prefix,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt)
{
    public bool HasSystemGrants { get; init; }
    public bool AllDomains { get; init; }
    public int DomainCount { get; init; }
}

public sealed record PermissionDomainOption(Guid Id, string Name);

public sealed record DeliveryRawMessageView(
    Guid DeliveryJobId,
    string FileName,
    string Content);
public sealed record DeliveryMessageDownloadView(
    Guid DeliveryJobId,
    string FileName,
    Stream Content);
public sealed record DeliveryAttemptDetail(
    Guid Id,
    int AttemptNumber,
    bool Succeeded,
    bool PermanentFailure,
    string Stage,
    string? MxHost,
    string? RemoteAddress,
    string? SmtpStatusCode,
    string? EnhancedStatusCode,
    string? TlsProtocol,
    string? TlsCipherSuite,
    long DurationMilliseconds,
    string? FailureCategory,
    DateTimeOffset? NextRetryAt,
    string? Response,
    string? SessionSummary,
    DateTimeOffset CreatedAt);
public sealed record DeliveryJobView(
    Guid Id,
    string Sender,
    string Recipient,
    DeliveryStatus Status,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString)] long? TraceId = null,
    string? InternetMessageId = null);
public sealed record DeliveryQueueSummary(
    int Pending,
    int Processing,
    int Deferred,
    int Failed,
    int DeliveredLast24Hours,
    int FailedLast24Hours,
    double AverageAttemptMillisecondsLast24Hours);
public sealed record DeliveryBatchItemResult(Guid Id, string Status, string? Detail);
public sealed record DeliveryBatchResult(
    IReadOnlyList<DeliveryBatchItemResult> Items,
    int Succeeded,
    int Failed);
public enum DeliveryJobScope
{
    Any = 0,
    Active = 1,
    History = 2,
    Failed = 3
}
public enum TlsReportDeliveryStatus
{
    Pending = 0,
    Retrying = 1,
    Failed = 2,
    Completed = 3
}
public enum TlsReportDeliveryStatusFilter
{
    Any = 0,
    Pending = 1,
    Retrying = 2,
    Failed = 3,
    Completed = 4
}
public sealed record TlsReportDeliveryView(
    Guid Id,
    string PolicyDomain,
    string ReportUri,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    TlsReportDeliveryStatus Status,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset? CompletedAt,
    string? LastError);
public sealed record TlsReportDeliveryDetail(
    Guid Id,
    string PolicyDomain,
    string ReportUri,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    TlsReportDeliveryStatus Status,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset? CompletedAt,
    string? LastError,
    string ReportJson);
public sealed record TlsReportRetryResult(bool Scheduled, bool Replayed);
public sealed record CreatedApiKey(Guid Id, string Value, DateTimeOffset? ExpiresAt);
public sealed record AdminUserView(
    Guid Id,
    string UserName,
    bool IsEnabled,
    DateTimeOffset CreatedAt,
    bool IsPrimary)
{
    public bool HasSystemGrants { get; init; }
    public bool AllDomains { get; init; }
    public int DomainCount { get; init; }
}
public sealed record FirewallRuleView(
    Guid Id,
    string Cidr,
    string? Note,
    bool IsEnabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
public sealed record DomainHealthView(
    int AccountCount,
    int EnabledAccountCount,
    int AliasCount,
    int PendingDeliveries,
    int FailedDeliveries,
    bool HasCertificate,
    DateTimeOffset? CertificateNotAfter,
    bool HasDkim,
    DateTimeOffset? LastAuditAt,
    int PendingQuarantineCount = 0);
public sealed record DomainAuditView(
    Guid Id,
    string Actor,
    string Action,
    string Resource,
    string? Detail,
    DateTimeOffset CreatedAt)
{
    public string ActionLabel => AuditLogService.Label(Action);
}
public sealed record ClientConnectionEndpoint(
    string Protocol,
    string HostName,
    int Port,
    ConnectionSecurity Security,
    bool AuthenticationRequired,
    string UserNameFormat,
    string Description);
public sealed record OutboundAddressOption(
    string Address,
    string InterfaceName,
    string AddressFamily);
public sealed record DomainManagementView(
    MailDomain Domain,
    DomainCertificate? Certificate,
    DomainDnsSettings DnsSettings,
    IReadOnlyList<ClientConnectionEndpoint> Connections,
    IReadOnlyList<OutboundAddressOption> OutboundAddressOptions);
public sealed record DomainListItemView(
    Guid Id,
    string Name,
    string? MailHostName,
    bool IsActive,
    DomainDnsCheckStatus DnsStatus,
    DateTimeOffset? DnsCheckedAt,
    bool HasCertificate,
    string? CertificateSubject,
    string? CertificateIssuer,
    DateTimeOffset? CertificateNotBefore,
    DateTimeOffset? CertificateNotAfter,
    string? DkimSelector,
    int AccountCount,
    long QuotaBytes,
    long UsedBytes,
    DateTimeOffset CreatedAt);

public enum DomainExpiryFilter
{
    Any = 0,
    Expired = 1,
    Within7Days = 2,
    Within30Days = 3,
    Within60Days = 4,
    Later = 5
}

public sealed record DomainSearchFilter(
    string? Search,
    bool? IsActive,
    bool? HasCertificate,
    DomainExpiryFilter Expiry = DomainExpiryFilter.Any,
    DomainDnsCheckStatus? DnsStatus = null);
public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount);
