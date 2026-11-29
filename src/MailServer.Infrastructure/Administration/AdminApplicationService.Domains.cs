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
    public async Task<IReadOnlyList<MailDomain>> GetDomainsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await BuildDomainQuery(db, null)
            .Include(x => x.Certificate)
            .Include(x => x.DnsSettings)
            .OrderBy(x => x.Name)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MailDomain>> GetDomainsAsync(
        PermittedDomainScope permittedScope,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await BuildDomainQuery(db, permittedScope)
            .Include(x => x.Certificate)
            .Include(x => x.DnsSettings)
            .OrderBy(x => x.Name)
            .ToListAsync(cancellationToken);
    }

    public async Task<int> PendingQuarantineCountAsync(PermittedDomainScope scope, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var allowed = BuildDomainQuery(db, scope).Select(d => d.Id);
        return await db.QuarantineRecords.CountAsync(q => q.Status == QuarantineStatus.PendingReview && allowed.Contains(q.DomainId), ct);
    }

    public async Task<PagedResult<PermissionDomainOption>> SearchPermissionDomainsAsync(
        string? search,
        int page,
        int pageSize,
        PermittedDomainScope permittedScope,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var normalizedSearch = NullIfWhiteSpace(search)?.ToLowerInvariant();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = BuildDomainQuery(db, permittedScope);
        if (normalizedSearch is not null)
            query = query.Where(domain => domain.Name.ToLower().Contains(normalizedSearch));
        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderBy(domain => domain.CreatedAt).ThenBy(domain => domain.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(domain => new PermissionDomainOption(domain.Id, domain.Name))
            .ToListAsync(cancellationToken);
        return new PagedResult<PermissionDomainOption>(items, page, pageSize, total);
    }

    public async Task<IReadOnlyList<PermissionDomainOption>> ResolvePermissionDomainsAsync(
        IReadOnlyCollection<Guid> ids,
        PermittedDomainScope permittedScope,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await BuildDomainQuery(db, permittedScope)
            .Where(domain => ids.Contains(domain.Id))
            .OrderBy(domain => domain.Name)
            .Select(domain => new PermissionDomainOption(domain.Id, domain.Name))
            .ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<DomainListItemView>> SearchDomainsAsync(
        DomainSearchFilter filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken) =>
        await SearchDomainsAsync(filter, page, pageSize, null, cancellationToken);

    public async Task<PagedResult<DomainListItemView>> SearchDomainsAsync(
        DomainSearchFilter filter,
        int page,
        int pageSize,
        PermittedDomainScope? permittedScope,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var normalizedSearch = NullIfWhiteSpace(filter.Search)?.ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = BuildDomainQuery(db, permittedScope);
        if (normalizedSearch is not null)
        {
            query = query.Where(x =>
                x.Name.Contains(normalizedSearch)
                || (x.MailHostName != null && x.MailHostName.Contains(normalizedSearch)));
        }
        if (filter.IsActive is { } isActive) query = query.Where(x => x.IsActive == isActive);
        if (filter.HasCertificate is { } hasCertificate)
            query = query.Where(x => (x.Certificate != null) == hasCertificate);
        if (filter.DnsStatus is { } dnsStatus)
        {
            query = query.Where(x =>
                db.DomainDnsChecks.Any(check => check.DomainId == x.Id && check.Status == dnsStatus)
                || (dnsStatus == DomainDnsCheckStatus.PendingConfiguration
                    && !db.DomainDnsChecks.Any(check => check.DomainId == x.Id)));
        }
        query = filter.Expiry switch
        {
            DomainExpiryFilter.Expired => query.Where(x => x.Certificate != null && x.Certificate.NotAfter < now),
            DomainExpiryFilter.Within7Days => query.Where(x => x.Certificate != null && x.Certificate.NotAfter >= now && x.Certificate.NotAfter <= now.AddDays(7)),
            DomainExpiryFilter.Within30Days => query.Where(x => x.Certificate != null && x.Certificate.NotAfter > now.AddDays(7) && x.Certificate.NotAfter <= now.AddDays(30)),
            DomainExpiryFilter.Within60Days => query.Where(x => x.Certificate != null && x.Certificate.NotAfter > now.AddDays(30) && x.Certificate.NotAfter <= now.AddDays(60)),
            DomainExpiryFilter.Later => query.Where(x => x.Certificate != null && x.Certificate.NotAfter > now.AddDays(60)),
            _ => query
        };

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderBy(x => x.Name)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new DomainListItemView(
                x.Id,
                x.Name,
                x.MailHostName,
                x.IsActive,
                db.DomainDnsChecks.Where(check => check.DomainId == x.Id)
                    .Select(check => (DomainDnsCheckStatus?)check.Status)
                    .SingleOrDefault() ?? DomainDnsCheckStatus.PendingConfiguration,
                db.DomainDnsChecks.Where(check => check.DomainId == x.Id)
                    .Select(check => check.CheckedAt)
                    .SingleOrDefault(),
                x.Certificate != null,
                x.Certificate == null ? null : x.Certificate.Subject,
                x.Certificate == null ? null : x.Certificate.Issuer,
                x.Certificate == null ? null : x.Certificate.NotBefore,
                x.Certificate == null ? null : x.Certificate.NotAfter,
                x.DkimSelector,
                db.Accounts.Count(account => account.DomainId == x.Id),
                x.QuotaBytes,
                x.UsedBytes,
                x.CreatedAt))
            .ToListAsync(cancellationToken);

        return new PagedResult<DomainListItemView>(rows, page, pageSize, total);
    }

    public Task<PagedResult<DomainListItemView>> SearchDomainsAsync(
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken) =>
        SearchDomainsAsync(new DomainSearchFilter(search, null, null), page, pageSize, cancellationToken);

    public async Task DeleteDomainsAsync(
        IReadOnlyCollection<Guid> domainIds,
        string actor,
        CancellationToken cancellationToken)
    {
        var ids = NormalizeDomainIds(domainIds);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var domains = await db.Domains.WhereIdIn(db, ids).ToListAsync(cancellationToken);
        if (domains.Count != ids.Length) throw new KeyNotFoundException("One or more domains were not found.");
        var activeNames = domains.Where(x => x.IsActive).Select(x => x.Name).ToArray();
        if (activeNames.Length > 0)
            throw new InvalidOperationException($"Disable domains before deletion: {string.Join(", ", activeNames)}.");
        var now = DateTimeOffset.UtcNow;
        var purgeAfter = now.AddDays(Math.Clamp(configuration.GetValue("Maintenance:SoftDeleteRetentionDays", 30), 1, 3650));
        foreach (var domain in domains)
        {
            domain.DeletedAt = now; domain.DeletedBy = actor; domain.PurgeAfter = purgeAfter; domain.IsActive = false;
            var domainAccounts = db.Accounts.Where(x => x.DomainId == domain.Id);
            var accounts = await domainAccounts.ToListAsync(cancellationToken);
            foreach (var account in accounts)
            {
                account.DeletedAt = now; account.DeletedBy = actor; account.PurgeAfter = purgeAfter; account.IsEnabled = false;
            }
            var domainMailboxes = db.Mailboxes.Where(x => domainAccounts.Any(account => account.Id == x.AccountId));
            foreach (var mailbox in await domainMailboxes.ToListAsync(cancellationToken))
            {
                mailbox.DeletedAt = now; mailbox.DeletedBy = actor; mailbox.PurgeAfter = purgeAfter;
            }
            foreach (var message in await db.MailboxMessages.Where(x => domainMailboxes.Any(mailbox => mailbox.Id == x.MailboxId)).ToListAsync(cancellationToken))
            {
                message.DeletedAt = now; message.DeletedBy = actor; message.PurgeAfter = purgeAfter;
            }
            db.CleanupQueue.Add(new CleanupQueueItem
            {
                ResourceType = CleanupResourceType.Domain, ResourceId = domain.Id, DomainId = domain.Id,
                EstimatedBytes = domain.UsedBytes, CreatedAt = now, PurgeAfter = purgeAfter
            });
            AddAudit(db, actor, "domain.soft-delete", $"domain:{domain.Id}", $"{domain.Name}; purgeAfter={purgeAfter:O}");
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        certificateProvider.Invalidate();
    }

    private async Task DeleteDomainsImmediatelyAsync(
        IReadOnlyCollection<Guid> domainIds,
        string actor,
        CancellationToken cancellationToken)
    {
        var ids = NormalizeDomainIds(domainIds);
        var securityRoot = configuration["SecurityAssets:RootPath"] ?? "security-assets";
        var managedFiles = new List<string>();
        var contentKeys = new List<string>();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var domains = await db.Domains.Include(x => x.Certificate)
            .Where(x => ids.Contains(x.Id)).ToListAsync(cancellationToken);
        if (domains.Count != ids.Length) throw new KeyNotFoundException("One or more domains were not found.");
        var activeNames = domains.Where(x => x.IsActive).Select(x => x.Name).ToArray();
        if (activeNames.Length > 0)
            throw new InvalidOperationException($"请先停用域名再删除：{string.Join("、", activeNames)}。");
        var messageIds = new HashSet<Guid>();
        foreach (var domain in domains)
        {
            var accountIds = await db.Accounts.Where(x => x.DomainId == domain.Id).Select(x => x.Id).ToListAsync(cancellationToken);
            var mailboxMessageIds = await db.MailboxMessages
                .Where(x => accountIds.Contains(x.Mailbox.AccountId))
                .Select(x => x.MessageId).ToListAsync(cancellationToken);
            messageIds.UnionWith(mailboxMessageIds);
            var suffix = "@" + domain.Name;
            var jobs = await db.DeliveryJobs
                .Where(x => x.Sender.EndsWith(suffix) || x.Recipient.EndsWith(suffix))
                .ToListAsync(cancellationToken);
            messageIds.UnionWith(jobs.Select(x => x.MessageId));
            db.DeliveryJobs.RemoveRange(jobs);
            if (domain.Certificate?.Source == CertificateSource.ManagedUpload)
            {
                managedFiles.Add(domain.Certificate.CertificatePath);
                managedFiles.Add(domain.Certificate.PrivateKeyPath);
            }
            if (!string.IsNullOrWhiteSpace(domain.DkimPrivateKeyPath)) managedFiles.Add(domain.DkimPrivateKeyPath);
            AddAudit(db, actor, "domain.delete", $"domain:{domain.Id}", domain.Name);
        }

        await db.Aliases.Where(x => ids.Contains(x.DomainId)).ExecuteDeleteAsync(cancellationToken);
        db.Domains.RemoveRange(domains);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var messageId in messageIds)
        {
            var referenced = await db.DeliveryJobs.AnyAsync(x => x.MessageId == messageId, cancellationToken)
                             || await db.MailboxMessages.AnyAsync(x => x.MessageId == messageId, cancellationToken)
                             || await db.SentCopyJobs.AnyAsync(x => x.MessageId == messageId, cancellationToken);
            if (referenced) continue;
            var message = await db.Messages.SingleOrDefaultAsync(x => x.Id == messageId, cancellationToken);
            if (message is null) continue;
            contentKeys.Add(message.ContentKey);
            db.Messages.Remove(message);
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        foreach (var path in managedFiles.Distinct(StringComparer.OrdinalIgnoreCase))
            SecurityAssetFiles.DeleteManagedFile(securityRoot, path);
        certificateProvider.Invalidate();
        foreach (var key in contentKeys.Distinct(StringComparer.OrdinalIgnoreCase))
            await contentStore.DeleteIfUnreferencedAsync(key, cancellationToken);
    }

    public async Task<DomainManagementView> GetDomainAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domain = await db.Domains.AsNoTracking()
            .Include(x => x.Certificate)
            .Include(x => x.DnsSettings)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        return new DomainManagementView(
            domain,
            domain.Certificate,
            domain.DnsSettings ?? new DomainDnsSettings { DomainId = domain.Id },
            BuildConnections(domain),
            BuildOutboundAddressOptions(domain));
    }

    public async Task<DomainHealthView> GetDomainHealthAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domain = await db.Domains.AsNoTracking()
            .Include(x => x.Certificate)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");

        var suffix = "@" + domain.Name;
        var lastAuditAt = await QueryDomainAuditRecords(db, id, includeMailboxSettings: false)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => (DateTimeOffset?)x.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        return new DomainHealthView(
            await db.Accounts.CountAsync(x => x.DomainId == id, cancellationToken),
            await db.Accounts.CountAsync(x => x.DomainId == id && x.IsEnabled, cancellationToken),
            await db.Aliases.CountAsync(x => x.DomainId == id && x.IsEnabled && x.TargetAccountId != null, cancellationToken),
            await db.DeliveryJobs.CountAsync(
                x => (x.Status == DeliveryStatus.Pending || x.Status == DeliveryStatus.Deferred)
                     && (x.Sender.EndsWith(suffix) || x.Recipient.EndsWith(suffix)),
                cancellationToken),
            await db.DeliveryJobs.CountAsync(
                x => x.Status == DeliveryStatus.Failed
                     && (x.Sender.EndsWith(suffix) || x.Recipient.EndsWith(suffix)),
                cancellationToken),
            domain.Certificate is not null,
            domain.Certificate?.NotAfter,
            !string.IsNullOrWhiteSpace(domain.DkimSelector) && !string.IsNullOrWhiteSpace(domain.DkimPublicKey),
            lastAuditAt,
            await db.QuarantineRecords.CountAsync(
                x => x.DomainId == id && x.Status == QuarantineStatus.PendingReview,
                cancellationToken));
    }

    public async Task<MailDomain> CreateDomainAsync(
        string name,
        string? dkimSelector,
        string? dkimPrivateKeyPath,
        string actor,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeDomain(name);
        var defaultMailHostName = $"mail.{normalized}";
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (await db.Domains.AnyAsync(x => x.Name == normalized, cancellationToken))
            throw new InvalidOperationException("Domain already exists.");
        if (await db.Domains.AnyAsync(x => x.MailHostName == defaultMailHostName, cancellationToken))
            throw new InvalidOperationException($"Default mail host name '{defaultMailHostName}' is already assigned.");
        var domain = new MailDomain
        {
            Name = normalized,
            MailHostName = defaultMailHostName,
            SmtpHostName = defaultMailHostName,
            DirectDeliverSameDomain = true,
            DkimSelector = NullIfWhiteSpace(dkimSelector),
            DkimPrivateKeyPath = NullIfWhiteSpace(dkimPrivateKeyPath),
            DnsSettings = new DomainDnsSettings()
        };
        db.Domains.Add(domain);
        AddAudit(db, actor, "domain.create", $"domain:{domain.Id}", normalized);
        await db.SaveChangesAsync(cancellationToken);
        return domain;
    }

    public async Task<MailDomain> UpdateDomainDetailsAsync(
        Guid id,
        string mailHostName,
        bool isActive,
        string actor,
        CancellationToken cancellationToken)
        => await UpdateDomainDetailsAsync(
            id,
            mailHostName,
            isActive,
            null,
            null,
            null,
            actor,
            cancellationToken);

    public async Task<MailDomain> UpdateDomainDetailsAsync(
        Guid id,
        string mailHostName,
        bool isActive,
        string? smtpHostName,
        string? outboundIpAddresses,
        string actor,
        CancellationToken cancellationToken)
        => await UpdateDomainDetailsAsync(
            id,
            mailHostName,
            isActive,
            smtpHostName,
            outboundIpAddresses,
            null,
            actor,
            cancellationToken);

    public async Task<MailDomain> UpdateDomainDetailsAsync(
        Guid id,
        string mailHostName,
        bool isActive,
        string? smtpHostName,
        string? outboundIpAddresses,
        bool? directDeliverSameDomain,
        string actor,
        CancellationToken cancellationToken)
    {
        var normalizedHost = NormalizeDomain(mailHostName);
        var normalizedSmtpHost = string.IsNullOrWhiteSpace(smtpHostName)
            ? null
            : NormalizeDomain(smtpHostName);
        var normalizedOutboundIps = NormalizeOutboundIpAddresses(outboundIpAddresses);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domain = await db.Domains.Include(x => x.Certificate)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        if (await db.Domains.AnyAsync(
                x => x.Id != id && x.MailHostName == normalizedHost,
                cancellationToken))
            throw new InvalidOperationException("Mail host name is already assigned to another domain.");
        if (domain.Certificate is not null
            && !domain.Certificate.SubjectAlternativeNames
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(name => CertificateNames.Matches(name, normalizedHost)))
            throw new InvalidOperationException("The active TLS certificate does not cover the new mail host name. Replace or delete the certificate first.");
        domain.MailHostName = normalizedHost;
        domain.SmtpHostName = normalizedSmtpHost;
        domain.OutboundIpAddresses = normalizedOutboundIps;
        if (directDeliverSameDomain is not null)
            domain.DirectDeliverSameDomain = directDeliverSameDomain.Value;
        domain.IsActive = isActive;
        AddAudit(db, actor, "domain.details.update", $"domain:{id}", normalizedHost);
        await db.SaveChangesAsync(cancellationToken);
        certificateProvider.Invalidate();
        return domain;
    }

    public async Task<MailDomain> UpdateDomainAsync(
        Guid id,
        bool? isActive,
        string? dkimSelector,
        string? dkimPrivateKeyPath,
        string actor,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domain = await db.Domains.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        if (isActive is not null) domain.IsActive = isActive.Value;
        if (dkimSelector is not null) domain.DkimSelector = NullIfWhiteSpace(dkimSelector);
        if (dkimPrivateKeyPath is not null) domain.DkimPrivateKeyPath = NullIfWhiteSpace(dkimPrivateKeyPath);
        AddAudit(db, actor, "domain.update", $"domain:{id}", null);
        await db.SaveChangesAsync(cancellationToken);
        if (isActive is not null) certificateProvider.Invalidate();
        return domain;
    }

    public async Task<MailDomain> UpdateDomainQuotaAsync(
        Guid id,
        long quotaBytes,
        string actor,
        CancellationToken cancellationToken)
    {
        if (quotaBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(quotaBytes), "Domain quota must be greater than zero.");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domain = await db.Domains.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Domain not found.");
        var usedBytes = domain.UsedBytes;
        if (quotaBytes < usedBytes)
            throw new InvalidOperationException("Domain quota cannot be lower than the currently used capacity.");
        var largestAccountQuota = await db.Accounts
            .Where(x => x.DomainId == id)
            .MaxAsync(x => (long?)x.QuotaBytes, cancellationToken) ?? 0;
        if (quotaBytes < largestAccountQuota)
            throw new InvalidOperationException("Domain quota cannot be lower than an account quota.");
        domain.QuotaBytes = quotaBytes;
        AddAudit(db, actor, "domain.quota.update", $"domain:{id}", quotaBytes.ToString());
        await db.SaveChangesAsync(cancellationToken);
        return domain;
    }

    public async Task<IReadOnlyList<DomainAuditView>> GetDomainAuditAsync(
        Guid domainId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Domains.AnyAsync(x => x.Id == domainId, cancellationToken))
            throw new KeyNotFoundException("Domain not found.");
        return await QueryDomainAuditRecords(db, domainId, includeMailboxSettings: true)
            .OrderByDescending(x => x.CreatedAt)
            .Take(100)
            .Select(x => new DomainAuditView(
                x.Id,
                x.Actor,
                x.Action,
                x.Resource,
                x.Detail,
                x.CreatedAt))
            .ToListAsync(cancellationToken);
    }

    private static IQueryable<MailDomain> BuildDomainQuery(
        MailDbContext db,
        PermittedDomainScope? permittedScope)
    {
        var query = db.Domains.AsNoTracking();
        if (permittedScope is null || permittedScope.AllDomains)
        {
            return query;
        }

        if (permittedScope.DomainIds.Count == 0)
        {
            return query.Where(_ => false);
        }

        var ids = permittedScope.DomainIds.ToArray();
        return query.Where(x => ids.Contains(x.Id));
    }

    private static IQueryable<AuditRecord> QueryDomainAuditRecords(
        MailDbContext db,
        Guid domainId,
        bool includeMailboxSettings)
    {
        var domainResource = $"domain:{domainId}";
        var accountResources = db.Accounts
            .Where(x => x.DomainId == domainId)
            .Select(x => "account:" + x.Id.ToString().ToLower());
        var aliasResources = db.Aliases
            .Where(x => x.DomainId == domainId)
            .Select(x => "alias:" + x.Id.ToString().ToLower());
        var ruleResources = db.MailRules
            .Where(x => x.DomainId == domainId)
            .Select(x => "mail-rule:" + x.Id.ToString().ToLower());
        var resources = accountResources.Concat(aliasResources).Concat(ruleResources);

        return db.AuditRecords.AsNoTracking().Where(x =>
            x.Resource == domainResource
            || (includeMailboxSettings && x.Resource == "settings:mailboxes")
            || resources.Contains(x.Resource));
    }

    private static string NormalizeDomain(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new FormatException("Invalid domain.");
        var value = name.Trim().TrimEnd('.').ToLowerInvariant();
        var labels = value.Split('.');
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 253
            || labels.Length < 2
            || labels.Any(label => label.Length is < 1 or > 63
                || !IsAsciiLetterOrDigit(label[0])
                || !IsAsciiLetterOrDigit(label[^1])
                || label.Any(character => !IsAsciiLetterOrDigit(character) && character != '-')))
            throw new FormatException("Invalid domain.");
        return value;
    }

    private static bool IsAsciiLetterOrDigit(char value) =>
        value is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static string? NormalizeOutboundIpAddresses(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var addresses = value.Split([',', ';', '\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item =>
            {
                if (!IPAddress.TryParse(item, out var address))
                    throw new FormatException($"Invalid outbound IP address: {item}");
                return address.ToString();
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return addresses.Length == 0 ? null : string.Join(Environment.NewLine, addresses);
    }

    private static IReadOnlyList<OutboundAddressOption> BuildOutboundAddressOptions(MailDomain domain)
    {
        var options = new Dictionary<string, OutboundAddressOption>(StringComparer.OrdinalIgnoreCase);
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up
                || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
            {
                var address = unicast.Address;
                if (!IsPublicAddress(address)) continue;
                var text = address.ToString();
                options.TryAdd(
                    text,
                    new OutboundAddressOption(
                        text,
                        networkInterface.Name,
                        address.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4"));
            }
        }

        foreach (var configured in ParseOutboundIpAddresses(domain.OutboundIpAddresses))
        {
            options.TryAdd(
                configured,
                new OutboundAddressOption(
                    configured,
                    "已保存配置",
                    IPAddress.Parse(configured).AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4"));
        }

        return options.Values
            .OrderBy(x => x.AddressFamily)
            .ThenBy(x => x.Address)
            .ToArray();
    }

    private static IEnumerable<string> ParseOutboundIpAddresses(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;
        foreach (var item in value.Split([',', ';', '\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IPAddress.TryParse(item, out var address)) yield return address.ToString();
        }
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] switch
            {
                0 or 10 or 127 => false,
                100 when bytes[1] is >= 64 and <= 127 => false,
                169 when bytes[1] == 254 => false,
                172 when bytes[1] is >= 16 and <= 31 => false,
                192 when bytes[1] == 168 => false,
                >= 224 => false,
                _ => true
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return !address.IsIPv6LinkLocal
                && !address.IsIPv6Multicast
                && !address.IsIPv6SiteLocal
                && (bytes[0] & 0xfe) != 0xfc;
        }

        return false;
    }

    private IReadOnlyList<ClientConnectionEndpoint> BuildConnections(MailDomain domain)
    {
        var hostName = domain.MailHostName ?? $"mail.{domain.Name}";
        var result = new List<ClientConnectionEndpoint>();
        foreach (var endpoint in ReadEndpoints("Smtp"))
        {
            result.Add(new ClientConnectionEndpoint(
                "SMTP",
                hostName,
                endpoint.Port,
                endpoint.Security,
                endpoint.RequireAuthentication,
                $"user@{domain.Name}",
                endpoint.Security == ConnectionSecurity.StartTls
                    ? "客户端先建立明文连接，再升级到 STARTTLS。"
                    : endpoint.Security == ConnectionSecurity.ImplicitTls
                        ? "客户端连接后立即进行 SSL/TLS 握手。"
                        : "未加密连接。"));
        }
        foreach (var endpoint in ReadEndpoints("Imap"))
        {
            result.Add(new ClientConnectionEndpoint(
                "IMAP",
                hostName,
                endpoint.Port,
                endpoint.Security,
                AuthenticationRequired: true,
                $"user@{domain.Name}",
                endpoint.Security == ConnectionSecurity.StartTls
                    ? "客户端先建立明文连接，再升级到 STARTTLS。"
                    : endpoint.Security == ConnectionSecurity.ImplicitTls
                        ? "客户端连接后立即进行 SSL/TLS 握手。"
                        : "未加密连接。"));
        }
        return result;
    }

    private IReadOnlyList<ConnectionEndpointConfiguration> ReadEndpoints(string sectionName)
    {
        var endpoints = configuration.GetSection($"{sectionName}:Endpoints")
            .Get<List<ConnectionEndpointConfiguration>>() ?? [];
        foreach (var endpoint in endpoints)
        {
            endpoint.ResolveSecurity(sectionName);
        }
        return endpoints;
    }

    private sealed class ConnectionEndpointConfiguration
    {
        public int Port { get; set; }
        public ConnectionSecurity Security { get; set; }
        public bool ImplicitTls { get; set; }
        public bool RequireAuthentication { get; set; }

        public void ResolveSecurity(string protocol)
        {
            if (ImplicitTls)
            {
                Security = ConnectionSecurity.ImplicitTls;
            }
            else if (Security == ConnectionSecurity.Plain
                     && (!string.Equals(protocol, "Smtp", StringComparison.OrdinalIgnoreCase) || Port != 25))
            {
                Security = ConnectionSecurity.StartTls;
            }
        }
    }
}
