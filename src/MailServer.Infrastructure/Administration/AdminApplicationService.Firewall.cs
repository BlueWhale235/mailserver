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
    public async Task<IReadOnlyList<FirewallRuleView>> GetFirewallRulesAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.FirewallRules.AsNoTracking()
            .OrderByDescending(x => x.IsEnabled)
            .ThenBy(x => x.Cidr)
            .Select(x => new FirewallRuleView(x.Id, x.Cidr, x.Note, x.IsEnabled, x.CreatedAt, x.UpdatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<FirewallRuleView>> SearchFirewallRulesAsync(
        string? search,
        bool? isEnabled,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var normalizedSearch = NullIfWhiteSpace(search)?.ToLowerInvariant();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.FirewallRules.AsNoTracking();
        if (normalizedSearch is not null)
        {
            query = query.Where(x =>
                x.Cidr.ToLower().Contains(normalizedSearch)
                || (x.Note != null && x.Note.ToLower().Contains(normalizedSearch)));
        }
        if (isEnabled is { } enabled) query = query.Where(x => x.IsEnabled == enabled);
        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.IsEnabled)
            .ThenBy(x => x.Cidr)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new FirewallRuleView(x.Id, x.Cidr, x.Note, x.IsEnabled, x.CreatedAt, x.UpdatedAt))
            .ToListAsync(cancellationToken);
        return new PagedResult<FirewallRuleView>(rows, page, pageSize, total);
    }

    public async Task<FirewallRuleView> CreateFirewallRuleAsync(
        string cidr,
        string? note,
        string actor,
        CancellationToken cancellationToken,
        string? requestId = null)
    {
        var normalized = IpFirewallRules.NormalizeCidr(cidr);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (await db.FirewallRules.AnyAsync(x => x.Cidr == normalized, cancellationToken))
            throw new InvalidOperationException("Firewall rule already exists.");
        var now = DateTimeOffset.UtcNow;
        var rule = new FirewallRule
        {
            Cidr = normalized,
            Note = NullIfWhiteSpace(note),
            CreatedAt = now,
            UpdatedAt = now
        };
        db.FirewallRules.Add(rule);
        AddAudit(db, actor, "firewall.create", $"firewall:{rule.Id}", normalized, requestId);
        var version = await ConfigurationVersionService.BumpAsync(db, ConfigurationScopes.Firewall, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        configurationCache?.ObserveCommittedVersion(ConfigurationScopes.Firewall, version);
        return new FirewallRuleView(rule.Id, rule.Cidr, rule.Note, rule.IsEnabled, rule.CreatedAt, rule.UpdatedAt);
    }

    public async Task<FirewallRuleView> UpdateFirewallRuleAsync(
        Guid id,
        bool isEnabled,
        string? note,
        string actor,
        CancellationToken cancellationToken,
        string? requestId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var rule = await db.FirewallRules.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Firewall rule not found.");
        rule.IsEnabled = isEnabled;
        rule.Note = NullIfWhiteSpace(note);
        rule.UpdatedAt = DateTimeOffset.UtcNow;
        AddAudit(db, actor, "firewall.update", $"firewall:{rule.Id}", $"{rule.Cidr}; enabled={isEnabled}", requestId);
        var version = await ConfigurationVersionService.BumpAsync(db, ConfigurationScopes.Firewall, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        configurationCache?.ObserveCommittedVersion(ConfigurationScopes.Firewall, version);
        return new FirewallRuleView(rule.Id, rule.Cidr, rule.Note, rule.IsEnabled, rule.CreatedAt, rule.UpdatedAt);
    }

    public async Task DeleteFirewallRuleAsync(
        Guid id,
        string actor,
        CancellationToken cancellationToken,
        string? requestId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var rule = await db.FirewallRules.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Firewall rule not found.");
        db.FirewallRules.Remove(rule);
        AddAudit(db, actor, "firewall.delete", $"firewall:{rule.Id}", rule.Cidr, requestId);
        var version = await ConfigurationVersionService.BumpAsync(db, ConfigurationScopes.Firewall, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        configurationCache?.ObserveCommittedVersion(ConfigurationScopes.Firewall, version);
    }
}
