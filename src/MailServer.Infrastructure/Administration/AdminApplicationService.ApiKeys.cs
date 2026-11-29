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
    public async Task<IReadOnlyList<ApiKeyView>> GetApiKeysAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.ApiKeys.AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new ApiKeyView(
                x.Id,
                x.Name,
                x.Prefix,
                x.CreatedBy,
                x.CreatedAt,
                x.LastUsedAt,
                x.ExpiresAt,
                x.RevokedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<ApiKeyView>> SearchApiKeysAsync(
        string? search,
        ApiKeyStatusFilter status,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var normalizedSearch = NullIfWhiteSpace(search)?.ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.ApiKeys.AsNoTracking();
        if (normalizedSearch is not null)
        {
            query = query.Where(x =>
                x.Name.ToLower().Contains(normalizedSearch)
                || x.Prefix.ToLower().Contains(normalizedSearch)
                || x.CreatedBy.ToLower().Contains(normalizedSearch));
        }

        query = status switch
        {
            ApiKeyStatusFilter.Active => query.Where(x => x.RevokedAt == null && (x.ExpiresAt == null || x.ExpiresAt > now)),
            ApiKeyStatusFilter.Revoked => query.Where(x => x.RevokedAt != null),
            ApiKeyStatusFilter.Expired => query.Where(x => x.RevokedAt == null && x.ExpiresAt != null && x.ExpiresAt <= now),
            _ => query
        };

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new ApiKeyView(
                x.Id,
                x.Name,
                x.Prefix,
                x.CreatedBy,
                x.CreatedAt,
                x.LastUsedAt,
                x.ExpiresAt,
                x.RevokedAt)
            {
                HasSystemGrants = db.PermissionGrants.Any(g => g.SubjectType == PermissionSubjectType.ApiKey && g.SubjectId == x.Id && g.ResourceType == ""),
                AllDomains = db.PermissionGrants.Any(g => g.SubjectType == PermissionSubjectType.ApiKey && g.SubjectId == x.Id && g.ResourceKey == "*"),
                DomainCount = db.PermissionGrants.Where(g => g.SubjectType == PermissionSubjectType.ApiKey && g.SubjectId == x.Id && g.ResourceType == "domain" && g.ResourceKey != "*")
                    .Select(g => g.ResourceKey).Distinct().Count()
            })
            .ToListAsync(cancellationToken);

        return new PagedResult<ApiKeyView>(rows, page, pageSize, total);
    }

    public async Task<CreatedApiKey> CreateApiKeyAsync(
        string name,
        IReadOnlyCollection<PermissionGrantInput> grants,
        DateTimeOffset? expiresAt,
        string actor,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new FormatException("API key name is required.");
        var normalizedGrants = PermissionService.NormalizeGrantInputs(grants);
        if (normalizedGrants.Count == 0)
            throw new InvalidOperationException("At least one permission grant is required.");
        var record = new ApiKeyRecord
        {
            Name = name.Trim(),
            Prefix = string.Empty,
            SecretHash = string.Empty,
            CreatedBy = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
            ExpiresAt = expiresAt
        };
        var value = AssignApiKeySecret(record);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ValidatePermissionGrantDomainsAsync(db, normalizedGrants, cancellationToken);
        db.ApiKeys.Add(record);
        AddPermissionGrants(db, PermissionSubjectType.ApiKey, record.Id, normalizedGrants, actor);
        AddAudit(db, actor, "api-key.create", $"api-key:{record.Id}", record.Name);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new CreatedApiKey(record.Id, value, expiresAt);
    }

    public Task<CreatedApiKey> CreateApiKeyAsync(
        string name,
        DateTimeOffset? expiresAt,
        string actor,
        CancellationToken cancellationToken) =>
        CreateApiKeyAsync(name, [PermissionService.FullAccessGrant()], expiresAt, actor, cancellationToken);

    public async Task<CreatedApiKey> RefreshApiKeyAsync(
        Guid id,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var key = await db.ApiKeys.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("API key not found.");
        var value = AssignApiKeySecret(key);
        key.LastUsedAt = null;
        key.RevokedAt = null;
        AddAudit(db, actor, "api-key.refresh", $"api-key:{id}", key.Name);
        await db.SaveChangesAsync(cancellationToken);
        return new CreatedApiKey(key.Id, value, key.ExpiresAt);
    }

    public async Task UpdateApiKeyExpiryAsync(Guid id, DateTimeOffset? expiresAt, string actor,
        CancellationToken cancellationToken)
    {
        if (expiresAt <= DateTimeOffset.UtcNow)
            throw new ArgumentException("到期时间必须晚于当前时间。", nameof(expiresAt));

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var key = await db.ApiKeys.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("API Key 不存在。");
        if (key.RevokedAt is not null)
            throw new InvalidOperationException("已吊销的 API Key 无法修改到期时间。");
        key.ExpiresAt = expiresAt?.ToUniversalTime();
        AddAudit(db, actor, "api-key.expiry.update", $"api-key:{id}", key.ExpiresAt?.ToString("O") ?? "永不过期");
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RevokeApiKeyAsync(Guid id, string actor, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var key = await db.ApiKeys.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("API key not found.");
        key.RevokedAt = DateTimeOffset.UtcNow;
        AddAudit(db, actor, "api-key.revoke", $"api-key:{id}", key.Name);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteApiKeyAsync(Guid id, string actor, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var key = await db.ApiKeys.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("API key not found.");
        await db.PermissionGrants
            .Where(x => x.SubjectType == PermissionSubjectType.ApiKey && x.SubjectId == id)
            .ExecuteDeleteAsync(cancellationToken);
        db.ApiKeys.Remove(key);
        AddAudit(db, actor, "api-key.delete", $"api-key:{id}", key.Name);
        await db.SaveChangesAsync(cancellationToken);
    }

    private string AssignApiKeySecret(ApiKeyRecord record)
    {
        var prefix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        record.Prefix = prefix;
        record.SecretHash = credentials.HashApiSecret(secret);
        return $"msk_{prefix}_{secret}";
    }
}
