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
    public async Task<IReadOnlyList<AliasView>> GetAliasesAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await BuildAliasQuery(db, null)
            .Include(x => x.TargetAccount).ThenInclude(x => x!.Domain)
            .OrderBy(x => x.Domain.Name)
            .ThenBy(x => x.SourceLocalPart)
            .Select(x => new AliasView(
                x.Id,
                x.SourceLocalPart + "@" + x.Domain.Name,
                x.TargetAccountId,
                x.TargetAccount == null ? null : x.TargetAccount.LocalPart + "@" + x.TargetAccount.Domain.Name,
                x.IsEnabled && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null && x.TargetAccount!.IsEnabled,
                x.DestinationAddress,
                x.Mode,
                x.IsEnabled && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null && x.TargetAccount!.IsEnabled,
                x.IsEnabled && x.Mode == MailAliasMode.SendReceive && x.TargetAccountId != null && x.TargetAccount!.IsEnabled))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AliasView>> GetAliasesAsync(
        PermittedDomainScope permittedScope,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await BuildAliasQuery(db, permittedScope)
            .Include(x => x.TargetAccount).ThenInclude(x => x!.Domain)
            .OrderBy(x => x.Domain.Name)
            .ThenBy(x => x.SourceLocalPart)
            .Select(x => new AliasView(
                x.Id,
                x.SourceLocalPart + "@" + x.Domain.Name,
                x.TargetAccountId,
                x.TargetAccount == null ? null : x.TargetAccount.LocalPart + "@" + x.TargetAccount.Domain.Name,
                x.IsEnabled && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null && x.TargetAccount!.IsEnabled,
                x.DestinationAddress,
                x.Mode,
                x.IsEnabled && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null && x.TargetAccount!.IsEnabled,
                x.IsEnabled && x.Mode == MailAliasMode.SendReceive && x.TargetAccountId != null && x.TargetAccount!.IsEnabled))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AliasView>> GetDomainAliasesAsync(
        Guid domainId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domainName = await db.Domains.AsNoTracking()
            .Where(x => x.Id == domainId)
            .Select(x => x.Name)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        return await db.Aliases.AsNoTracking()
            .Include(x => x.TargetAccount).ThenInclude(x => x!.Domain)
            .Where(x => x.DomainId == domainId)
            .OrderBy(x => x.SourceLocalPart)
            .Select(x => new AliasView(
                x.Id,
                x.SourceLocalPart + "@" + domainName,
                x.TargetAccountId,
                x.TargetAccount == null ? null : x.TargetAccount.LocalPart + "@" + x.TargetAccount.Domain.Name,
                x.IsEnabled && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null && x.TargetAccount!.IsEnabled,
                x.DestinationAddress,
                x.Mode,
                x.IsEnabled && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null && x.TargetAccount!.IsEnabled,
                x.IsEnabled && x.Mode == MailAliasMode.SendReceive && x.TargetAccountId != null && x.TargetAccount!.IsEnabled))
            .ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<AliasView>> SearchDomainAliasesAsync(
        Guid domainId,
        string? search,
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
        var query = db.Aliases.AsNoTracking()
            .Include(x => x.TargetAccount).ThenInclude(x => x!.Domain)
            .Where(x => x.DomainId == domainId);
        var normalizedSearch = search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalizedSearch))
        {
            query = query.Where(x => (x.SourceLocalPart + "@" + domainName).Contains(normalizedSearch)
                || (x.DestinationAddress != null && x.DestinationAddress.Contains(normalizedSearch))
                || (x.TargetAccount != null && (x.TargetAccount.LocalPart + "@" + x.TargetAccount.Domain.Name).Contains(normalizedSearch)));
        }
        var total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderBy(x => x.SourceLocalPart)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new AliasView(
                x.Id,
                x.SourceLocalPart + "@" + domainName,
                x.TargetAccountId,
                x.TargetAccount == null ? null : x.TargetAccount.LocalPart + "@" + x.TargetAccount.Domain.Name,
                x.IsEnabled && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null && x.TargetAccount!.IsEnabled,
                x.DestinationAddress,
                x.Mode,
                x.IsEnabled && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null && x.TargetAccount!.IsEnabled,
                x.IsEnabled && x.Mode == MailAliasMode.SendReceive && x.TargetAccountId != null && x.TargetAccount!.IsEnabled))
            .ToListAsync(cancellationToken);
        return new PagedResult<AliasView>(rows, page, pageSize, total);
    }

    public async Task<AliasView> CreateAliasAsync(
        string source,
        Guid targetAccountId,
        string actor,
        CancellationToken cancellationToken)
        => await CreateAliasAsync(source, targetAccountId, MailAliasMode.SendReceive, actor, cancellationToken);

    public async Task<AliasView> CreateAliasAsync(
        string source,
        Guid targetAccountId,
        MailAliasMode mode,
        string actor,
        CancellationToken cancellationToken)
    {
        if (!TrySplitAddress(source, out var localPart, out var domainName))
            throw new FormatException("Invalid alias address.");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var domain = await db.Domains.SingleOrDefaultAsync(x => x.Name == domainName, cancellationToken)
            ?? throw new InvalidOperationException("Domain does not exist.");
        var result = await CreateAliasCoreAsync(db, domain, localPart, targetAccountId, mode, actor, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<AliasView> CreateDomainAliasAsync(
        Guid domainId,
        string sourceLocalPart,
        Guid targetAccountId,
        string actor,
        CancellationToken cancellationToken)
        => await CreateDomainAliasAsync(domainId, sourceLocalPart, targetAccountId, MailAliasMode.SendReceive, actor, cancellationToken);

    public async Task<AliasView> CreateDomainAliasAsync(
        Guid domainId,
        string sourceLocalPart,
        Guid targetAccountId,
        MailAliasMode mode,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var domain = await db.Domains.SingleOrDefaultAsync(x => x.Id == domainId, cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        var localPart = NormalizeLocalPartForDomain(sourceLocalPart, domain.Name);
        var result = await CreateAliasCoreAsync(db, domain, localPart, targetAccountId, mode, actor, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<AliasView> CreateDomainAliasAsync(
        Guid domainId,
        string sourceLocalPart,
        string targetAddress,
        string actor,
        CancellationToken cancellationToken)
    {
        if (!TrySplitAddress(targetAddress, out var localPart, out var domainName))
            throw new FormatException("Invalid target account address.");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var targetAccountId = await db.Accounts
            .Where(x => x.DomainId == domainId && x.LocalPart == localPart && x.Domain.Name == domainName)
            .Select(x => (Guid?)x.Id)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("Target account does not exist in this domain.");
        return await CreateDomainAliasAsync(domainId, sourceLocalPart, targetAccountId, actor, cancellationToken);
    }

    public async Task<AliasView> RebindAliasAsync(
        Guid id,
        Guid targetAccountId,
        string actor,
        CancellationToken cancellationToken)
        => await UpdateAliasAsync(id, null, targetAccountId, MailAliasMode.SendReceive, actor, cancellationToken);

    public async Task<AliasView> UpdateAliasAsync(
        Guid id,
        string? sourceLocalPart,
        Guid? targetAccountId,
        MailAliasMode? mode,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var alias = await db.Aliases.Include(x => x.Domain)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Alias not found.");
        var normalizedLocalPart = sourceLocalPart is null
            ? alias.SourceLocalPart
            : NormalizeLocalPartForDomain(sourceLocalPart, alias.Domain.Name);
        if (await db.Aliases.AnyAsync(
                x => x.Id != alias.Id && x.DomainId == alias.DomainId && x.SourceLocalPart == normalizedLocalPart,
                cancellationToken))
            throw new InvalidOperationException("别名地址已存在。");
        if (await db.Accounts.AnyAsync(
                x => x.DomainId == alias.DomainId && x.LocalPart == normalizedLocalPart,
                cancellationToken))
            throw new InvalidOperationException("该地址已被邮箱账号使用。");
        var requestedMode = mode ?? alias.Mode;
        var requestedTargetId = targetAccountId ?? alias.TargetAccountId;
        if (requestedTargetId is null)
        {
            if (requestedMode != MailAliasMode.Disabled)
                throw new InvalidOperationException("启用别名必须绑定目标账号。");
            alias.SourceLocalPart = normalizedLocalPart;
            alias.Mode = MailAliasMode.Disabled;
            alias.IsEnabled = false;
            AddAudit(db, actor, "alias.update", $"alias:{alias.Id}", $"{normalizedLocalPart}:Disabled");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ToAliasView(alias, null);
        }
        var target = await db.Accounts.Include(x => x.Domain)
            .SingleOrDefaultAsync(x => x.Id == requestedTargetId.Value, cancellationToken)
            ?? throw new KeyNotFoundException("目标账号不存在。");
        if (target.DomainId != alias.DomainId)
            throw new InvalidOperationException("别名与目标账号必须属于同一邮件域。");
        if (!target.IsEnabled && requestedMode != MailAliasMode.Disabled)
            throw new InvalidOperationException("目标账号已停用，请选择启用的账号。");
        alias.SourceLocalPart = normalizedLocalPart;
        alias.TargetAccountId = target.Id;
        alias.DestinationAddress = $"{target.LocalPart}@{target.Domain.Name}";
        alias.Mode = requestedMode;
        alias.IsEnabled = requestedMode != MailAliasMode.Disabled;
        AddAudit(db, actor, "alias.update", $"alias:{alias.Id}", $"{normalizedLocalPart}:{requestedMode}->{alias.DestinationAddress}");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToAliasView(alias, target);
    }

    public async Task DeleteAliasAsync(Guid id, string actor, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var alias = await db.Aliases.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Alias not found.");
        db.Aliases.Remove(alias);
        AddAudit(db, actor, "alias.delete", $"alias:{id}", null);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateDomainAliasesModeAsync(
        Guid domainId,
        IReadOnlyCollection<Guid> aliasIds,
        MailAliasMode mode,
        string actor,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var ids = aliasIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var aliases = await db.Aliases.Include(x => x.TargetAccount)
            .Where(x => x.DomainId == domainId && ids.Contains(x.Id))
            .ToListAsync(cancellationToken);
        if (aliases.Count != ids.Length) throw new KeyNotFoundException("One or more aliases were not found in this domain.");
        if (mode != MailAliasMode.Disabled && aliases.Any(x => x.TargetAccountId == null || x.TargetAccount == null || !x.TargetAccount.IsEnabled))
            throw new InvalidOperationException("Enabled aliases require an enabled target account.");
        foreach (var alias in aliases) { alias.Mode = mode; alias.IsEnabled = mode != MailAliasMode.Disabled; }
        AddAudit(db, actor, "alias.batch-mode", $"domain:{domainId}", $"count={aliases.Count};mode={mode}");
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteDomainAliasesAsync(
        Guid domainId,
        IReadOnlyCollection<Guid> aliasIds,
        string actor,
        CancellationToken cancellationToken)
    {
        var ids = aliasIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var aliases = await db.Aliases.Where(x => x.DomainId == domainId && ids.Contains(x.Id)).ToListAsync(cancellationToken);
        if (aliases.Count != ids.Length) throw new KeyNotFoundException("One or more aliases were not found in this domain.");
        db.Aliases.RemoveRange(aliases);
        AddAudit(db, actor, "alias.batch-delete", $"domain:{domainId}", $"count={aliases.Count}");
        await db.SaveChangesAsync(cancellationToken);
    }

    private static IQueryable<MailAlias> BuildAliasQuery(
        MailDbContext db,
        PermittedDomainScope? permittedScope)
    {
        var query = db.Aliases.AsNoTracking();
        if (permittedScope is null || permittedScope.AllDomains) return query;
        if (permittedScope.DomainIds.Count == 0) return query.Where(_ => false);
        var ids = permittedScope.DomainIds.ToArray();
        return query.Where(x => ids.Contains(x.DomainId));
    }

    private static async Task<AliasView> CreateAliasCoreAsync(
        MailDbContext db,
        MailDomain domain,
        string localPart,
        Guid targetAccountId,
        MailAliasMode mode,
        string actor,
        CancellationToken cancellationToken)
    {
        if (await db.Aliases.AnyAsync(
                x => x.DomainId == domain.Id && x.SourceLocalPart == localPart,
                cancellationToken))
            throw new InvalidOperationException("别名地址已存在。");
        if (await db.Accounts.AnyAsync(
                x => x.DomainId == domain.Id && x.LocalPart == localPart,
                cancellationToken))
            throw new InvalidOperationException("该地址已被邮箱账号使用。");
        var target = await db.Accounts.Include(x => x.Domain)
            .SingleOrDefaultAsync(x => x.Id == targetAccountId, cancellationToken)
            ?? throw new KeyNotFoundException("目标账号不存在。");
        if (target.DomainId != domain.Id)
            throw new InvalidOperationException("别名与目标账号必须属于同一邮件域。");
        if (!target.IsEnabled && mode != MailAliasMode.Disabled)
            throw new InvalidOperationException("目标账号已停用，请选择启用的账号。");
        var targetAddress = $"{target.LocalPart}@{target.Domain.Name}";
        var alias = new MailAlias
        {
            DomainId = domain.Id,
            SourceLocalPart = localPart,
            TargetAccountId = target.Id,
            DestinationAddress = targetAddress,
            Mode = mode,
            IsEnabled = mode != MailAliasMode.Disabled
        };
        db.Aliases.Add(alias);
        AddAudit(db, actor, "alias.create", $"alias:{alias.Id}", $"{localPart}@{domain.Name}->{targetAddress}");
        await db.SaveChangesAsync(cancellationToken);
        return ToAliasView(alias, target);
    }

    private static AliasView ToAliasView(MailAlias alias, MailAccount? target)
    {
        var targetEnabled = target?.IsEnabled == true;
        var canReceive = alias.IsEnabled && alias.Mode != MailAliasMode.Disabled && targetEnabled;
        var canSend = canReceive && alias.Mode == MailAliasMode.SendReceive;
        return new AliasView(
            alias.Id,
            $"{alias.SourceLocalPart}@{alias.Domain.Name}",
            alias.TargetAccountId,
            target is null ? alias.DestinationAddress : $"{target.LocalPart}@{target.Domain.Name}",
            canReceive,
            alias.DestinationAddress,
            alias.Mode,
            canReceive,
            canSend);
    }
}
