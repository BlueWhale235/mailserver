using System.Net;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Spf;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Cryptography;

namespace MailServer.Infrastructure;

public enum InboundAuthenticationMode { Disabled, Observe, Enforce }

public enum InboundAuthenticationAction { Record, Quarantine, Defer, Reject }

public sealed class InboundAuthenticationOptions
{
    public const string SectionName = "InboundAuthentication";
    public InboundAuthenticationMode Mode { get; set; } = InboundAuthenticationMode.Observe;
    public InboundAuthenticationAction LocalSpoofAction { get; set; } = InboundAuthenticationAction.Quarantine;
    public bool DeferOnTemporaryError { get; set; }
    public int TimeoutSeconds { get; set; } = 5;
}

public sealed record InboundAuthenticationDecision(InboundAuthenticationAction Action, string Detail);

public sealed class InboundAuthenticationService(
    DmarcVerifier verifier,
    IDbContextFactory<MailDbContext> dbFactory,
    IOptionsMonitor<InboundAuthenticationOptions> options,
    ILogger<InboundAuthenticationService> logger)
{
    public const string SourceName = "入站发件人认证";

    public async Task<InboundAuthenticationDecision> EvaluateAsync(
        string sender, string? helo, IPAddress? peer, Stream rawMessage, CancellationToken cancellationToken)
    {
        var policy = options.CurrentValue;
        if (policy.Mode == InboundAuthenticationMode.Disabled)
            return new(InboundAuthenticationAction.Record, string.Empty);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(policy.TimeoutSeconds));
        var token = deadline.Token;
        var detail = "认证验证超时";
        var status = DmarcStatus.TempError;
        var publishedPolicy = DmarcPolicy.None;
        var temporaryError = true;
        var localSpoof = false;
        try
        {
            var mailFromDomain = GetDomain(sender);
            var spfIdentity = mailFromDomain ?? (sender.Length == 0 ? NormalizeDomain(helo) : null);
            var spf = await CheckSpfAsync(peer, helo, sender, spfIdentity, token);

            rawMessage.Position = 0;
            var message = await MimeMessage.LoadAsync(rawMessage, MimeContentStorage.Source, token);
            var dkim = await verifier.DkimVerifier.VerifyAsync(message, token);
            var dmarc = await verifier.VerifyAsync(message, dkim, spf, token);
            status = dmarc.Status;
            publishedPolicy = dmarc.Policy ?? DmarcPolicy.None;

            var authors = message.From.Mailboxes.Select(x => GetDomain(x.Address)).OfType<string>().Distinct().ToArray();
            var possibleSpoofs = authors.Append(mailFromDomain).OfType<string>().Distinct().Where(domain =>
                !((dmarc.Status == DmarcStatus.Pass && domain == NormalizeDomain(dmarc.AuthorDomain))
                  || (spf.Status == SpfStatus.Pass && domain == mailFromDomain)
                  || dkim.Any(result => result.Status == DkimSignatureStatus.Pass && domain == NormalizeDomain(result.Domain))))
                .ToArray();
            var authenticationUnavailable = spf.Status == SpfStatus.TempError
                || dkim.Any(result => result.Status == DkimSignatureStatus.TempError);
            temporaryError = status == DmarcStatus.TempError
                || (status != DmarcStatus.Pass && status != DmarcStatus.Fail && authenticationUnavailable);

            if (possibleSpoofs.Length > 0)
            {
                await using var db = await dbFactory.CreateDbContextAsync(token);
                var localClaims = await db.Domains.AsNoTracking()
                    .Where(domain => domain.IsActive && possibleSpoofs.Contains(domain.Name))
                    .Select(domain => domain.Name).ToListAsync(token);
                var unresolvedClaims = localClaims.Count(domain =>
                    (spf.Status == SpfStatus.TempError && domain == spfIdentity)
                    || dkim.Any(result => result.Status == DkimSignatureStatus.TempError
                        && domain == NormalizeDomain(result.Domain)));
                localSpoof = localClaims.Count > unresolvedClaims;
                temporaryError |= !localSpoof && unresolvedClaims > 0;
            }

            var signatures = dkim.Length == 0 ? "None" : string.Join(", ", dkim.Select(signature =>
                $"{NormalizeDomain(signature.Domain) ?? "-"}={signature.Status} ({signature.Reason})"));
            detail = $"MAIL FROM 域={mailFromDomain ?? "-"} | From 域={NormalizeDomain(dmarc.AuthorDomain) ?? authors.FirstOrDefault() ?? "-"}"
                + $" | SPF={spf.Status} ({spfIdentity ?? "-"}) | DKIM={signatures}"
                + $" | DMARC={status} (p={publishedPolicy}, SPF 对齐={dmarc.SpfAligned}, DKIM 对齐={dmarc.DkimAligned})";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            temporaryError = true;
        }
        catch (FormatException)
        {
            detail = "无法解析发件人认证所需的邮件头";
            temporaryError = false;
        }
        finally
        {
            rawMessage.Position = 0;
        }

        var (proposed, rule) = Decide(policy, status, publishedPolicy, temporaryError, localSpoof);
        var action = policy.Mode == InboundAuthenticationMode.Enforce ? proposed : InboundAuthenticationAction.Record;
        detail = $"{rule} | {detail}";
        detail = string.Concat(detail.Where(character => !char.IsControl(character)).Take(2048));
        if (status != DmarcStatus.Pass || localSpoof || proposed != InboundAuthenticationAction.Record)
            logger.LogInformation("Inbound authentication from {Peer}: action={Action}, proposed={Proposed}, {Detail}",
                peer, action, proposed, detail);
        if (proposed != InboundAuthenticationAction.Record && action != InboundAuthenticationAction.Quarantine)
            await RecordDecisionAsync(action, proposed, detail, peer, cancellationToken);
        return new(action, detail);
    }

    private async Task RecordDecisionAsync(InboundAuthenticationAction action, InboundAuthenticationAction proposed,
        string detail, IPAddress? peer, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            db.AuditRecords.Add(new AuditRecord
            {
                Actor = "smtp",
                Action = action == InboundAuthenticationAction.Reject ? "smtp.sender.rejected" : "smtp.inbound.authentication",
                Resource = "smtp:inbound-authentication",
                Category = AuditCategory.Security,
                Status = action == InboundAuthenticationAction.Reject ? AuditStatus.Failed : AuditStatus.Warning,
                RemoteAddress = peer?.ToString(),
                Detail = $"action={action}; proposed={proposed}; {detail}"
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is DbUpdateException or System.Data.Common.DbException)
        {
            logger.LogWarning(exception, "Could not audit inbound authentication for {Peer}.", peer);
        }
    }

    private static (InboundAuthenticationAction Action, string Rule) Decide(
        InboundAuthenticationOptions options, DmarcStatus dmarc, DmarcPolicy publishedPolicy,
        bool temporaryError, bool localSpoof)
    {
        if (temporaryError)
            return (options.DeferOnTemporaryError ? InboundAuthenticationAction.Defer : InboundAuthenticationAction.Record,
                "验证暂时不可用");

        if (localSpoof && options.LocalSpoofAction != InboundAuthenticationAction.Record)
            return (options.LocalSpoofAction, "疑似冒用本地域名");

        if (dmarc == DmarcStatus.Fail && publishedPolicy is DmarcPolicy.Quarantine or DmarcPolicy.Reject)
            return (InboundAuthenticationAction.Quarantine, "DMARC 失败");

        return (InboundAuthenticationAction.Record, localSpoof ? "疑似冒用本地域名" : "记录发件人认证结果");
    }

    private static async Task<SpfCheckResult> CheckSpfAsync(
        IPAddress? peer, string? helo, string sender, string? domain, CancellationToken cancellationToken)
    {
        if (domain is null) return new(SpfStatus.None, string.Empty);
        if (peer is null) return new(SpfStatus.TempError, domain);
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();

        var validator = new SpfValidator { DnsLookupLimit = 10 };
        if (NormalizeDomain(helo) is { } heloDomain)
            validator.HeloDomain = DomainName.Parse(heloDomain);

        var result = await validator.CheckHostAsync(peer, domain,
            sender.Length == 0 ? $"postmaster@{domain}" : sender, false, cancellationToken);
        var status = result.Result switch
        {
            SpfQualifier.Neutral => SpfStatus.Neutral,
            SpfQualifier.Pass => SpfStatus.Pass,
            SpfQualifier.Fail => SpfStatus.Fail,
            SpfQualifier.SoftFail => SpfStatus.SoftFail,
            SpfQualifier.TempError => SpfStatus.TempError,
            SpfQualifier.PermError => SpfStatus.PermError,
            _ => SpfStatus.None
        };
        return new(status, domain);
    }

    private static string? GetDomain(string address) =>
        AddressParser.TrySplit(address, out _, out var domain) ? NormalizeDomain(domain) : null;

    private static string? NormalizeDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return null;
        try
        {
            var ascii = new System.Globalization.IdnMapping().GetAscii(domain.TrimEnd('.')).ToLowerInvariant();
            return Uri.CheckHostName(ascii) == UriHostNameType.Dns ? ascii : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
