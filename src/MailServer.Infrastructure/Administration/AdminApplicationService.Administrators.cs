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
    public async Task<AdminUser?> AuthenticateAsync(
        string userName,
        string password,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var normalized = userName.Trim().ToLowerInvariant();
        var admin = await db.AdminUsers.SingleOrDefaultAsync(
            x => x.UserName == normalized && x.IsEnabled,
            cancellationToken);
        if (admin is null || !credentials.VerifyPassword(admin.PasswordHash, password, out var upgraded))
        {
            return null;
        }

        if (upgraded is not null)
        {
            // 登录时顺手升级旧密码哈希，降低单独迁移凭据算法的运维成本。
            admin.PasswordHash = upgraded;
            await db.SaveChangesAsync(cancellationToken);
        }

        return admin;
    }

    public async Task<Guid> CreateAdminAsync(
        string userName,
        string password,
        CancellationToken cancellationToken)
    {
        var admin = await CreateAdminUserAsync(userName, password, true, "system", cancellationToken);
        return admin.Id;
    }

    public async Task<PagedResult<AdminUserView>> SearchAdminUsersAsync(
        string? search,
        AdminUserStatusFilter status,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var normalizedSearch = NullIfWhiteSpace(search);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var primaryAdminId = await db.AdminUsers.AsNoTracking()
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var query = db.AdminUsers.AsNoTracking();
        if (normalizedSearch is not null)
        {
            query = query.Where(x => x.UserName.Contains(normalizedSearch));
        }

        query = status switch
        {
            AdminUserStatusFilter.Enabled => query.Where(x => x.IsEnabled),
            AdminUserStatusFilter.Disabled => query.Where(x => !x.IsEnabled),
            _ => query
        };

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new AdminUserView(x.Id, x.UserName, x.IsEnabled, x.CreatedAt, x.Id == primaryAdminId)
            {
                HasSystemGrants = db.PermissionGrants.Any(g => g.SubjectType == PermissionSubjectType.AdminUser && g.SubjectId == x.Id && g.ResourceType == ""),
                AllDomains = db.PermissionGrants.Any(g => g.SubjectType == PermissionSubjectType.AdminUser && g.SubjectId == x.Id && g.ResourceKey == "*"),
                DomainCount = db.PermissionGrants.Where(g => g.SubjectType == PermissionSubjectType.AdminUser && g.SubjectId == x.Id && g.ResourceType == "domain" && g.ResourceKey != "*")
                    .Select(g => g.ResourceKey).Distinct().Count()
            })
            .ToListAsync(cancellationToken);
        return new PagedResult<AdminUserView>(rows, page, pageSize, total);
    }

    public async Task<AdminUserView> CreateAdminUserAsync(
        string userName,
        string password,
        bool isEnabled,
        string actor,
        CancellationToken cancellationToken) =>
        await CreateAdminUserAsync(
            userName,
            password,
            isEnabled,
            [PermissionService.FullAccessGrant()],
            actor,
            cancellationToken);

    public async Task<AdminUserView> CreateAdminUserAsync(
        string userName,
        string password,
        bool isEnabled,
        IReadOnlyCollection<PermissionGrantInput> grants,
        string actor,
        CancellationToken cancellationToken)
    {
        ValidatePassword(password);
        var normalizedGrants = PermissionService.NormalizeGrantInputs(grants);
        if (normalizedGrants.Count == 0)
            throw new InvalidOperationException("At least one permission grant is required.");
        var normalized = userName.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized)) throw new FormatException("Administrator name is required.");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var isFirstAdmin = !await db.AdminUsers.AnyAsync(cancellationToken);
        if (isFirstAdmin)
        {
            normalizedGrants = [PermissionService.FullAccessGrant()];
            isEnabled = true;
        }
        await ValidatePermissionGrantDomainsAsync(db, normalizedGrants, cancellationToken);
        if (await db.AdminUsers.AnyAsync(x => x.UserName == normalized, cancellationToken))
            throw new InvalidOperationException("Administrator already exists.");
        var admin = new AdminUser
        {
            UserName = normalized,
            PasswordHash = credentials.HashPassword(password),
            IsEnabled = isEnabled
        };
        db.AdminUsers.Add(admin);
        AddPermissionGrants(db, PermissionSubjectType.AdminUser, admin.Id, normalizedGrants, actor);
        AddAudit(db, actor, "admin.create", $"admin:{admin.Id}", admin.UserName);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new AdminUserView(admin.Id, admin.UserName, admin.IsEnabled, admin.CreatedAt, isFirstAdmin);
    }

    public async Task<AdminUserView> UpdateAdminUserAsync(
        Guid id,
        string userName,
        bool isEnabled,
        string? newPassword,
        string actor,
        CancellationToken cancellationToken)
    {
        var normalized = userName.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized)) throw new FormatException("Administrator name is required.");
        if (!string.IsNullOrWhiteSpace(newPassword)) ValidatePassword(newPassword);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var admin = await db.AdminUsers.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Administrator not found.");
        var isPrimary = await IsPrimaryAdminAsync(db, id, cancellationToken);
        if (isPrimary && (!string.Equals(admin.UserName, normalized, StringComparison.Ordinal) || !isEnabled))
            throw new InvalidOperationException("The initial administrator name and enabled status cannot be modified.");
        if (await db.AdminUsers.AnyAsync(x => x.Id != id && x.UserName == normalized, cancellationToken))
            throw new InvalidOperationException("Administrator already exists.");
        if (!isEnabled && admin.IsEnabled)
        {
            await permissions.EnsureAdminCanBeDisabledOrDeletedAsync(id, cancellationToken);
            var remainingEnabled = await db.AdminUsers.CountAsync(x => x.IsEnabled && x.Id != id, cancellationToken);
            if (remainingEnabled == 0)
                throw new InvalidOperationException("At least one enabled administrator is required.");
        }

        admin.UserName = normalized;
        admin.IsEnabled = isEnabled;
        if (!string.IsNullOrWhiteSpace(newPassword))
        {
            admin.PasswordHash = credentials.HashPassword(newPassword);
        }

        AddAudit(db, actor, "admin.update", $"admin:{id}", admin.UserName);
        await db.SaveChangesAsync(cancellationToken);
        return new AdminUserView(admin.Id, admin.UserName, admin.IsEnabled, admin.CreatedAt, isPrimary);
    }

    public async Task DeleteAdminUserAsync(
        Guid id,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var admin = await db.AdminUsers.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Administrator not found.");
        if (await IsPrimaryAdminAsync(db, id, cancellationToken))
            throw new InvalidOperationException("The initial administrator cannot be deleted.");
        if (admin.IsEnabled)
        {
            await permissions.EnsureAdminCanBeDisabledOrDeletedAsync(id, cancellationToken);
            var remainingEnabled = await db.AdminUsers.CountAsync(x => x.IsEnabled && x.Id != id, cancellationToken);
            if (remainingEnabled == 0)
                throw new InvalidOperationException("At least one enabled administrator is required.");
        }

        await db.PermissionGrants
            .Where(x => x.SubjectType == PermissionSubjectType.AdminUser && x.SubjectId == id)
            .ExecuteDeleteAsync(cancellationToken);
        db.AdminUsers.Remove(admin);
        AddAudit(db, actor, "admin.delete", $"admin:{id}", admin.UserName);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task<bool> IsPrimaryAdminAsync(
        MailDbContext db,
        Guid adminId,
        CancellationToken cancellationToken)
    {
        var primaryAdminId = await db.AdminUsers.AsNoTracking()
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return primaryAdminId == adminId;
    }

    public async Task ChangeAdminPasswordAsync(
        Guid id,
        string? currentPassword,
        string newPassword,
        bool requireCurrentPassword,
        string actor,
        CancellationToken cancellationToken)
    {
        ValidatePassword(newPassword);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var admin = await db.AdminUsers.SingleOrDefaultAsync(x => x.Id == id && x.IsEnabled, cancellationToken)
            ?? throw new KeyNotFoundException("Administrator not found.");
        if (requireCurrentPassword
            && (currentPassword is null
                || !credentials.VerifyPassword(admin.PasswordHash, currentPassword, out _)))
            throw new UnauthorizedAccessException("Current password is invalid.");
        admin.PasswordHash = credentials.HashPassword(newPassword);
        AddAudit(db, actor, "admin.password", $"admin:{id}", null);
        await db.SaveChangesAsync(cancellationToken);
    }
}
