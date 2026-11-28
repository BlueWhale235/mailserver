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
    public Task<DeliverySettingsView> GetDeliverySettingsAsync(CancellationToken cancellationToken) =>
        systemSettings.GetDeliverySettingsAsync(cancellationToken);

    public async Task<DeliverySettingsView> UpdateDeliverySettingsAsync(
        DeliverySettingsView settings,
        string actor,
        CancellationToken cancellationToken)
    {
        var saved = await systemSettings.SaveDeliverySettingsAsync(settings, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        AddAudit(db, actor, "settings.delivery.update", "settings:delivery", null);
        await db.SaveChangesAsync(cancellationToken);
        return saved;
    }

    public Task<SmtpSettingsView> GetSmtpSettingsAsync(CancellationToken cancellationToken) =>
        systemSettings.GetSmtpSettingsAsync(cancellationToken);

    public async Task<SmtpSettingsView> UpdateSmtpSettingsAsync(
        SmtpSettingsView settings,
        string actor,
        CancellationToken cancellationToken)
    {
        var saved = await systemSettings.SaveSmtpSettingsAsync(settings, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        AddAudit(db, actor, "settings.smtp.update", "settings:smtp", $"timeout={settings.CommandTimeoutSeconds}");
        await db.SaveChangesAsync(cancellationToken);
        return saved;
    }

    public Task<MailboxSettingsView> GetMailboxSettingsAsync(CancellationToken cancellationToken) =>
        systemSettings.GetMailboxSettingsAsync(cancellationToken);

    public async Task<MailboxSettingsView> UpdateMailboxSettingsAsync(
        MailboxSettingsView settings,
        string actor,
        CancellationToken cancellationToken)
    {
        var saved = await systemSettings.SaveMailboxSettingsAsync(settings, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        AddAudit(db, actor, "settings.mailboxes.update", "settings:mailboxes", string.Join('\n', saved.DefaultFolders));
        await db.SaveChangesAsync(cancellationToken);
        return saved;
    }

    public Task<MailboxSettingsView> GetDomainMailboxSettingsAsync(Guid domainId, CancellationToken cancellationToken) =>
        systemSettings.GetDomainMailboxSettingsAsync(domainId, cancellationToken);

    public async Task<MailboxSettingsView> UpdateDomainMailboxSettingsAsync(
        Guid domainId,
        MailboxSettingsView settings,
        string actor,
        CancellationToken cancellationToken)
    {
        var current = await systemSettings.GetDomainMailboxSettingsAsync(domainId, cancellationToken);
        var requested = MailboxNames.NormalizeDefaults(settings.DefaultFolders);
        var removed = current.DefaultFolders
            .Where(folder => !MailboxNames.IsSystemFolder(folder))
            .Where(folder => !requested.Contains(folder, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (removed.Length > 0)
            throw new InvalidOperationException("Folders must be removed through the safe deletion workflow.");
        var saved = await systemSettings.SaveDomainMailboxSettingsAsync(domainId, settings, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        AddAudit(db, actor, "settings.mailboxes.update", $"domain:{domainId}", string.Join('\n', saved.DefaultFolders));
        await db.SaveChangesAsync(cancellationToken);
        return saved;
    }

    public Task<MessageTemplateSettingsView> GetMessageTemplateSettingsAsync(
        CancellationToken cancellationToken) =>
        systemSettings.GetMessageTemplateSettingsAsync(cancellationToken);

    public async Task<MessageTemplateSettingsView> UpdateMessageTemplateSettingsAsync(
        MessageTemplateSettingsView settings,
        string actor,
        CancellationToken cancellationToken)
    {
        var saved = await systemSettings.SaveMessageTemplateSettingsAsync(settings, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        AddAudit(db, actor, "settings.message-templates.update", "settings:message-templates", null);
        await db.SaveChangesAsync(cancellationToken);
        return saved;
    }

    public Task<CertificateSelectionSettingsView> GetCertificateSelectionSettingsAsync(
        CancellationToken cancellationToken) =>
        systemSettings.GetCertificateSelectionSettingsAsync(cancellationToken);

    public async Task<CertificateSelectionSettingsView> UpdateCertificateSelectionSettingsAsync(
        CertificateSelectionSettingsView settings,
        string actor,
        CancellationToken cancellationToken)
    {
        var saved = await systemSettings.SaveCertificateSelectionSettingsAsync(settings, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        AddAudit(
            db,
            actor,
            "settings.certificates.update",
            "settings:certificates",
            $"{saved.DefaultMailHostName ?? string.Empty};fallback={saved.AllowSingleCertificateFallback}");
        await db.SaveChangesAsync(cancellationToken);
        certificateProvider.Invalidate();
        return saved;
    }

    public Task<DnsDiagnosticResult> DiagnoseDnsAsync(
        string domain,
        string? selector,
        CancellationToken cancellationToken) =>
        dnsDiagnostics.InspectAsync(domain, selector, cancellationToken);
}
