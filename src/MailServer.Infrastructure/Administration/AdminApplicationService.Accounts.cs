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
    public async Task<IReadOnlyList<AccountView>> GetAccountsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await BuildAccountQuery(db, null)
            .OrderBy(x => x.Domain.Name)
            .ThenBy(x => x.LocalPart)
            .Select(x => new AccountView(
                x.Id,
                x.LocalPart + "@" + x.Domain.Name,
                x.IsEnabled,
                x.QuotaBytes,
                x.UsedBytes,
                x.CreatedAt,
                db.Aliases.Count(alias => alias.TargetAccountId == x.Id)))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AccountView>> GetAccountsAsync(
        PermittedDomainScope permittedScope,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await BuildAccountQuery(db, permittedScope)
            .OrderBy(x => x.Domain.Name)
            .ThenBy(x => x.LocalPart)
            .Select(x => new AccountView(
                x.Id,
                x.LocalPart + "@" + x.Domain.Name,
                x.IsEnabled,
                x.QuotaBytes,
                x.UsedBytes,
                x.CreatedAt,
                db.Aliases.Count(alias => alias.TargetAccountId == x.Id)))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AccountView>> GetDomainAccountsAsync(
        Guid domainId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domainName = await db.Domains.AsNoTracking()
            .Where(x => x.Id == domainId)
            .Select(x => x.Name)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        return await db.Accounts.AsNoTracking()
            .Where(x => x.DomainId == domainId)
            .OrderByDescending(x => x.IsEnabled)
            .ThenBy(x => x.LocalPart)
            .Select(x => new AccountView(
                x.Id,
                x.LocalPart + "@" + domainName,
                x.IsEnabled,
                x.QuotaBytes,
                x.UsedBytes,
                x.CreatedAt,
                db.Aliases.Count(alias => alias.TargetAccountId == x.Id)))
            .ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<AccountView>> SearchDomainAccountsAsync(
        Guid domainId,
        string? search,
        bool? isEnabled,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domainName = await db.Domains.AsNoTracking().Where(x => x.Id == domainId)
            .Select(x => x.Name).SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        var query = db.Accounts.AsNoTracking().Where(x => x.DomainId == domainId);
        if (isEnabled is not null) query = query.Where(x => x.IsEnabled == isEnabled.Value);
        var normalizedSearch = search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalizedSearch))
            query = query.Where(x => (x.LocalPart + "@" + domainName).Contains(normalizedSearch));
        var total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderByDescending(x => x.IsEnabled).ThenBy(x => x.LocalPart)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new AccountView(
                x.Id,
                x.LocalPart + "@" + domainName,
                x.IsEnabled,
                x.QuotaBytes,
                x.UsedBytes,
                x.CreatedAt,
                db.Aliases.Count(alias => alias.TargetAccountId == x.Id)))
            .ToListAsync(cancellationToken);
        return new PagedResult<AccountView>(rows, page, pageSize, total);
    }

    public async Task<AccountView> CreateAccountAsync(
        string address,
        string password,
        long? quotaBytes,
        string actor,
        CancellationToken cancellationToken)
    {
        if (!TrySplitAddress(address, out var localPart, out var domainName))
            throw new FormatException("邮箱地址格式无效。");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var domain = await db.Domains.SingleOrDefaultAsync(x => x.Name == domainName, cancellationToken)
            ?? throw new InvalidOperationException("Domain does not exist.");
        var result = await CreateAccountCoreAsync(db, domain, localPart, password, quotaBytes, actor, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<AccountView> CreateDomainAccountAsync(
        Guid domainId,
        string localPart,
        string password,
        long? quotaBytes,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var domain = await db.Domains.SingleOrDefaultAsync(x => x.Id == domainId, cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        var normalizedLocalPart = NormalizeLocalPartForDomain(localPart, domain.Name);
        var result = await CreateAccountCoreAsync(db, domain, normalizedLocalPart, password, quotaBytes, actor, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task UpdateAccountAsync(
        Guid id,
        bool? enabled,
        long? quotaBytes,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts
            .Include(x => x.Domain)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Account not found.");
        if (enabled is not null) account.IsEnabled = enabled.Value;
        if (quotaBytes is not null)
        {
            if (quotaBytes <= 0) throw new ArgumentOutOfRangeException(nameof(quotaBytes));
            if (quotaBytes.Value > account.Domain.QuotaBytes)
                throw new InvalidOperationException("账号配额不能超过邮件域配额。");
            var usedBytes = account.UsedBytes;
            if (quotaBytes.Value < usedBytes)
                throw new InvalidOperationException("账号配额不能小于当前已用容量。");
            account.QuotaBytes = quotaBytes.Value;
        }
        AddAudit(db, actor, "account.update", $"account:{id}", null);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAccountAsync(
        Guid id,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var account = await db.Accounts.Include(x => x.Domain).SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Account not found.");
        if (account.IsEnabled) throw new InvalidOperationException("请先停用账号，再执行软删除。");
        var now = DateTimeOffset.UtcNow;
        var purgeAfter = now.AddDays(Math.Clamp(configuration.GetValue("Maintenance:SoftDeleteRetentionDays", 30), 1, 3650));
        account.DeletedAt = now; account.DeletedBy = actor; account.PurgeAfter = purgeAfter;
        var mailboxes = await db.Mailboxes.Where(x => x.AccountId == id).ToListAsync(cancellationToken);
        foreach (var mailbox in mailboxes)
        {
            mailbox.DeletedAt = now; mailbox.DeletedBy = actor; mailbox.PurgeAfter = purgeAfter;
        }
        var mailboxIds = mailboxes.Select(x => x.Id).ToArray();
        foreach (var message in await db.MailboxMessages.Where(x => mailboxIds.Contains(x.MailboxId)).ToListAsync(cancellationToken))
        {
            message.DeletedAt = now; message.DeletedBy = actor; message.PurgeAfter = purgeAfter;
        }
        db.CleanupQueue.Add(new CleanupQueueItem
        {
            ResourceType = CleanupResourceType.Account,
            ResourceId = account.Id,
            AccountId = account.Id,
            DomainId = account.DomainId,
            EstimatedBytes = account.UsedBytes,
            CreatedAt = now,
            PurgeAfter = purgeAfter
        });
        AddAudit(db, actor, "account.soft-delete", $"account:{account.Id}", $"purgeAfter={purgeAfter:O}");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DisableDomainAccountsAsync(
        Guid domainId,
        IReadOnlyCollection<Guid> accountIds,
        string actor,
        CancellationToken cancellationToken)
    {
        var ids = accountIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.Accounts
            .Where(x => x.DomainId == domainId && ids.Contains(x.Id))
            .ToListAsync(cancellationToken);
        if (accounts.Count != ids.Length) throw new KeyNotFoundException("One or more accounts were not found in this domain.");
        foreach (var account in accounts) account.IsEnabled = false;
        AddAudit(db, actor, "account.batch-disable", $"domain:{domainId}", $"count={accounts.Count}");
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task EnableDomainAccountsAsync(
        Guid domainId,
        IReadOnlyCollection<Guid> accountIds,
        string actor,
        CancellationToken cancellationToken)
    {
        var ids = accountIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.Accounts
            .Where(x => x.DomainId == domainId && ids.Contains(x.Id))
            .ToListAsync(cancellationToken);
        if (accounts.Count != ids.Length) throw new KeyNotFoundException("One or more accounts were not found in this domain.");
        foreach (var account in accounts) account.IsEnabled = true;
        AddAudit(db, actor, "account.batch-enable", $"domain:{domainId}", $"count={accounts.Count}");
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteDomainAccountsAsync(
        Guid domainId,
        IReadOnlyCollection<Guid> accountIds,
        string actor,
        CancellationToken cancellationToken)
    {
        var ids = accountIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var accounts = await db.Accounts.Include(x => x.Domain)
            .Where(x => x.DomainId == domainId && ids.Contains(x.Id))
            .ToListAsync(cancellationToken);
        if (accounts.Count != ids.Length) throw new KeyNotFoundException("One or more accounts were not found in this domain.");
        if (accounts.Any(x => x.IsEnabled)) throw new InvalidOperationException("请先停用全部所选账号，再执行软删除。");

        var now = DateTimeOffset.UtcNow;
        var purgeAfter = now.AddDays(Math.Clamp(configuration.GetValue("Maintenance:SoftDeleteRetentionDays", 30), 1, 3650));
        var mailboxes = await db.Mailboxes.Where(x => ids.Contains(x.AccountId)).ToListAsync(cancellationToken);
        var mailboxIds = mailboxes.Select(x => x.Id).ToArray();
        var messages = await db.MailboxMessages.Where(x => mailboxIds.Contains(x.MailboxId)).ToListAsync(cancellationToken);
        foreach (var account in accounts)
        {
            account.DeletedAt = now; account.DeletedBy = actor; account.PurgeAfter = purgeAfter;
            db.CleanupQueue.Add(new CleanupQueueItem
            {
                ResourceType = CleanupResourceType.Account,
                ResourceId = account.Id,
                AccountId = account.Id,
                DomainId = account.DomainId,
                EstimatedBytes = account.UsedBytes,
                CreatedAt = now,
                PurgeAfter = purgeAfter
            });
        }
        foreach (var mailbox in mailboxes) { mailbox.DeletedAt = now; mailbox.DeletedBy = actor; mailbox.PurgeAfter = purgeAfter; }
        foreach (var message in messages) { message.DeletedAt = now; message.DeletedBy = actor; message.PurgeAfter = purgeAfter; }
        AddAudit(db, actor, "account.batch-soft-delete", $"domain:{domainId}", $"count={accounts.Count};purgeAfter={purgeAfter:O}");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetAccountPasswordAsync(
        Guid id,
        string password,
        string actor,
        CancellationToken cancellationToken)
    {
        ValidatePassword(password);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Account not found.");
        account.PasswordHash = credentials.HashPassword(password);
        AddAudit(db, actor, "account.password", $"account:{id}", null);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static IQueryable<MailAccount> BuildAccountQuery(
        MailDbContext db,
        PermittedDomainScope? permittedScope)
    {
        var query = db.Accounts.AsNoTracking();
        if (permittedScope is null || permittedScope.AllDomains) return query;
        if (permittedScope.DomainIds.Count == 0) return query.Where(_ => false);
        var ids = permittedScope.DomainIds.ToArray();
        return query.Where(x => ids.Contains(x.DomainId));
    }

    private async Task<AccountView> CreateAccountCoreAsync(
        MailDbContext db,
        MailDomain domain,
        string localPart,
        string password,
        long? quotaBytes,
        string actor,
        CancellationToken cancellationToken)
    {
        ValidatePassword(password);
        var mailboxSettings = await systemSettings.GetDomainMailboxSettingsAsync(domain.Id, cancellationToken);
        if (await db.Accounts.AnyAsync(
                x => x.DomainId == domain.Id && x.LocalPart == localPart,
                cancellationToken))
            throw new InvalidOperationException("账号地址已存在。");
        if (await db.Aliases.AnyAsync(
                x => x.DomainId == domain.Id && x.SourceLocalPart == localPart,
                cancellationToken))
            throw new InvalidOperationException("该地址已被邮箱别名使用。");

        var account = new MailAccount
        {
            DomainId = domain.Id,
            LocalPart = localPart,
            PasswordHash = credentials.HashPassword(password),
            QuotaBytes = quotaBytes is > 0 ? quotaBytes.Value : Math.Min(1_073_741_824, domain.QuotaBytes)
        };
        if (account.QuotaBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(quotaBytes), "Account quota must be greater than zero.");
        if (account.QuotaBytes > domain.QuotaBytes)
            throw new InvalidOperationException("账号配额不能超过邮件域配额。");
        db.Accounts.Add(account);
        foreach (var folder in mailboxSettings.DefaultFolders)
        {
            db.Mailboxes.Add(new Mailbox { Account = account, Name = folder });
        }

        var address = $"{account.LocalPart}@{domain.Name}";
        AddAudit(db, actor, "account.create", $"account:{account.Id}", address);
        await db.SaveChangesAsync(cancellationToken);
        return new AccountView(
            account.Id,
            address,
            account.IsEnabled,
            account.QuotaBytes,
            0,
            account.CreatedAt,
            0);
    }
}
