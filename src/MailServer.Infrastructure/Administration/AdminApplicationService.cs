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
/// 管理端应用服务，承载 JSON API 的业务操作，避免 HTTP 端点直接操作 DbContext。
/// </summary>
public sealed partial class AdminApplicationService(
    IDbContextFactory<MailDbContext> dbFactory,
    ICredentialService credentials,
    IDeliveryQueue deliveryQueue,
    DnsDiagnosticService dnsDiagnostics,
    IConfiguration configuration,
    SystemSettingsService systemSettings,
    IMessageContentStore contentStore,
    DomainCertificateProvider certificateProvider,
    PermissionService permissions,
    ConfigurationSnapshotCache? configurationCache = null)
{
    private static void AddAudit(
        MailDbContext db,
        string actor,
        string action,
        string resource,
        string? detail,
        string? requestId = null) =>
        db.AuditRecords.Add(new AuditRecord
        {
            Actor = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
            Action = action,
            Resource = resource,
            Detail = detail,
            RequestId = requestId
        });

    private static void AddPermissionGrants(
        MailDbContext db,
        PermissionSubjectType subjectType,
        Guid subjectId,
        IReadOnlyList<PermissionGrantInput> grants,
        string actor)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var grant in grants)
        {
            db.PermissionGrants.Add(new PermissionGrant
            {
                SubjectType = subjectType,
                SubjectId = subjectId,
                PermissionCode = grant.PermissionCode,
                ResourceType = grant.ResourceType ?? string.Empty,
                ResourceKey = grant.ResourceKey ?? string.Empty,
                CreatedBy = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
                CreatedAt = now
            });
        }
    }

    private static async Task ValidatePermissionGrantDomainsAsync(
        MailDbContext db,
        IReadOnlyList<PermissionGrantInput> grants,
        CancellationToken cancellationToken)
    {
        var domainIds = grants
            .Where(x => string.Equals(x.ResourceType, PermissionService.DomainResourceType, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(x.ResourceKey, PermissionService.AllResources, StringComparison.Ordinal))
            .Select(x => Guid.Parse(x.ResourceKey!))
            .Distinct()
            .ToArray();
        if (domainIds.Length == 0) return;
        var existing = await db.Domains.CountAsync(x => domainIds.Contains(x.Id), cancellationToken);
        if (existing != domainIds.Length)
            throw new KeyNotFoundException("One or more permission domains were not found.");
    }

    private static Guid[] NormalizeDomainIds(IReadOnlyCollection<Guid> domainIds)
    {
        var ids = domainIds.Where(x => x != Guid.Empty).Distinct().ToArray();
        if (ids.Length is < 1 or > 100) throw new InvalidOperationException("Select between 1 and 100 domains.");
        return ids;
    }

    private static string NormalizeLocalPartForDomain(string value, string domainName)
    {
        var trimmed = value.Trim().ToLowerInvariant();
        if (trimmed.Contains('@'))
        {
            if (!TrySplitAddress(trimmed, out var localPart, out var suppliedDomain)
                || !string.Equals(suppliedDomain, domainName, StringComparison.OrdinalIgnoreCase))
                throw new FormatException("邮箱地址格式无效。");
            return localPart;
        }

        if (!TrySplitAddress($"{trimmed}@{domainName}", out var normalizedLocalPart, out _))
            throw new FormatException("邮箱地址格式无效。");
        return normalizedLocalPart;
    }

    private static bool TrySplitAddress(string address, out string localPart, out string domain)
    {
        var normalized = address.Trim().ToLowerInvariant();
        var split = normalized.LastIndexOf('@');
        if (split <= 0 || split == normalized.Length - 1)
        {
            localPart = string.Empty;
            domain = string.Empty;
            return false;
        }
        localPart = normalized[..split];
        domain = NormalizeDomain(normalized[(split + 1)..]);
        return localPart.Length <= 128
               && !localPart.Any(character => char.IsWhiteSpace(character) || character is '<' or '>' or '@');
    }

    private static void ValidatePassword(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 12)
            throw new FormatException("密码至少需要 12 个字符。");
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
