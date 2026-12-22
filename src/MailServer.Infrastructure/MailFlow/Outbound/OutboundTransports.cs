using DnsClient;
using MailKit.Net.Smtp;
using MailKit.Security;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Utils;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Diagnostics;

namespace MailServer.Infrastructure;

public interface ILeaseAwareBatchTransport : IBatchOutboundTransport
{
    Task<IReadOnlyDictionary<long, DeliveryResult>> DeliverBatchAsync(
        IReadOnlyList<DeliveryJob> jobs, Stream content, Func<long, bool> ownsLease, CancellationToken cancellationToken);
}

/// <summary>
/// 直接查询收件域 MX 并投递到 25 端口的传输实现，同时处理 MTA-STS、DANE 和 TLS-RPT 记录。
/// </summary>
public sealed class DirectMxTransport(
    LookupClient lookupClient,
    IDbContextFactory<MailDbContext> dbFactory,
    SrsService srs,
    TransportSecurityPolicyService transportSecurity,
    ILogger<DirectMxTransport> logger,
    RelaySettingsService? relaySettings = null,
    RelayRootService? relay = null,
    SmtpConnectionPool? connectionPool = null,
    ResourceRuntime? resources = null,
    ConfigurationSnapshotCache? configurationCache = null) : ILeaseAwareBatchTransport
{
    // A short-lived ordering hint only. Never bypass DNS, TLS policy or EHLO.
    private readonly BudgetCache _mx = resources?.CacheBudgets.Peers ?? new(256 << 10);
    private sealed record Peer(bool Secure, bool Pipelining);
    private int Preference(string domain, string host) =>
        _mx.TryGetValue((domain, host), out var value) && value is Peer p
            ? (p.Secure ? 2 : 0) + (p.Pipelining ? 1 : 0) : 0;

    internal static DeliveryResult? ClassifyMxResponse(DnsResponseCode code) => code switch
    {
        DnsResponseCode.NoError => null,
        DnsResponseCode.NotExistentDomain => DeliveryResult.Permanent("550 5.1.2 Recipient domain does not exist."),
        _ => DeliveryResult.Temporary($"451 4.4.3 DNS lookup failed: {code}")
    };

    internal static string? ExtractEnhancedStatusCode(string response)
    {
        var match = System.Text.RegularExpressions.Regex.Match(response, @"(?<![\d.])[245]\.\d{1,3}\.\d{1,3}(?![\d.])",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success ? match.Value : null;
    }

    // An explicit empty mailbox encodes SMTP's legal MAIL FROM:<> without
    // substituting the message's From header as the envelope sender.
    internal static MailboxAddress ParseEnvelopeSender(string sender) =>
        sender == string.Empty ? new MailboxAddress(string.Empty, string.Empty) : MailboxAddress.Parse(sender);

    internal const int DeliveryPort = 25;
    internal const SecureSocketOptions DeliverySecurity = SecureSocketOptions.StartTlsWhenAvailable;

    public Task<DeliveryResult> DeliverAsync(DeliveryJob job, Stream content, CancellationToken cancellationToken) =>
        DeliverCoreAsync(job, content, () => [job.Recipient], null, cancellationToken);

    public Task<IReadOnlyDictionary<long, DeliveryResult>> DeliverBatchAsync(
        IReadOnlyList<DeliveryJob> jobs, Stream content, CancellationToken cancellationToken) =>
        DeliverBatchAsync(jobs, content, _ => true, cancellationToken);

    public async Task<IReadOnlyDictionary<long, DeliveryResult>> DeliverBatchAsync(
        IReadOnlyList<DeliveryJob> jobs, Stream content, Func<long, bool> ownsLease, CancellationToken cancellationToken)
    {
        if (jobs.Count == 0) return new Dictionary<long, DeliveryResult>();
        var first = jobs[0];
        static string Domain(DeliveryJob value) => AddressParser.TrySplit(value.Recipient, out _, out var domain) ? domain : string.Empty;
        if (jobs.Any(x => x.MessageId != first.MessageId || x.Sender != first.Sender || x.RouteDomainId != first.RouteDomainId
            || x.OriginRuleId != first.OriginRuleId || x.ForwardDepth != first.ForwardDepth || Domain(x) != Domain(first)))
            throw new ArgumentException("Batch jobs must share content, sender, recipient domain, route and forwarding trace.", nameof(jobs));
        var rejected = new Dictionary<string, DeliveryResult>(StringComparer.Ordinal);
        var active = jobs;
        string[] SelectRecipients()
        {
            // DNS, signing and connection setup can span several renewal intervals.
            active = jobs.Where(x => ownsLease(x.Id)).ToArray();
            return active.Select(x => x.Recipient).Distinct(StringComparer.Ordinal).ToArray();
        }
        var result = await DeliverCoreAsync(first, content, SelectRecipients, rejected, cancellationToken);
        return active.ToDictionary(x => x.Id, x => rejected.GetValueOrDefault(x.Recipient) ?? result);
    }

    private async Task<DeliveryResult> DeliverCoreAsync(DeliveryJob job, Stream content,
        Func<string[]> selectRecipients, Dictionary<string, DeliveryResult>? rejected, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        if (!AddressParser.TrySplit(job.Recipient, out _, out var domain))
        {
            return DeliveryResult.Permanent("Invalid recipient address.", diagnostic: new DeliveryDiagnostic("SMTP", DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: "invalid-recipient"));
        }

        IReadOnlyList<string> hosts;
        var mxDnssecAuthenticated = false;
        try
        {
            // MX 解析失败通常是临时性 DNS 问题；没有 MX 时按 SMTP 标准回退到域名本身。
            var response = await PerformanceTelemetry.MeasureAsync("dns.mx", () => lookupClient.QueryAsync(domain, QueryType.MX, cancellationToken: cancellationToken));
            if (ClassifyMxResponse((DnsResponseCode)response.Header.ResponseCode) is { } failure) return failure;
            mxDnssecAuthenticated = transportSecurity.IsTrustedDnssecResponse(response);
            var mxRecords = response.Answers.MxRecords().ToArray();
            if (mxRecords.Length == 1 && mxRecords[0].Preference == 0 && mxRecords[0].Exchange.Value == ".")
            {
                return DeliveryResult.Permanent(
                    "Recipient domain publishes Null MX and does not accept email.",
                    diagnostic: new DeliveryDiagnostic("DNS", DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: "null-mx"));
            }
            hosts = mxRecords.Where(x => x.Exchange.Value != ".")
                .GroupBy(x => x.Preference)
                .OrderBy(group => group.Key)
                .SelectMany(group => group.OrderByDescending(x => Preference(domain, x.Exchange.Value.TrimEnd('.'))).ThenBy(_ => Random.Shared.Next()))
                .Select(x => x.Exchange.Value.TrimEnd('.'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (hosts.Count == 0)
            {
                hosts = [domain];
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (exception is DnsResponseException dns && ClassifyMxResponse(dns.Code) is { } failure) return failure;
            logger.LogWarning(
                exception,
                "MX lookup failed for delivery job {JobId}: recipient={Recipient}, domain={Domain}.",
                job.Id,
                job.Recipient,
                domain);
            return DeliveryResult.Temporary($"MX lookup failed: {exception.Message}", diagnostic: new DeliveryDiagnostic("DNS", DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: "dns-error"));
        }

        logger.LogInformation(
            "Direct MX delivery job {JobId} resolved {HostCount} host(s) for domain={Domain}, recipient={Recipient}.",
            job.Id,
            hosts.Count,
            domain,
            job.Recipient);
        // The content store supplies a seekable file. Spool other streams to disk so a
        // large message never needs a second complete managed-memory copy.
        await using var spool = content.CanSeek ? null : new FileStream(
            Path.Combine(Path.GetTempPath(), $"mailserver-outbound-{System.Guid.NewGuid()}.tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        if (spool is not null)
        {
            await content.CopyToAsync(spool, cancellationToken);
            spool.Position = 0;
            content = spool;
        }
        var start = content.Position;
        var header = new byte[64 * 1024];
        var headerLength = 0;
        while (headerLength < header.Length)
        {
            var read = await content.ReadAsync(header.AsMemory(headerLength), cancellationToken);
            if (read == 0) break;
            headerLength += read;
        }
        content.Position = start;
        var suppressTlsReporting = Encoding.ASCII.GetString(header, 0, headerLength)
            .Contains("TLS-Report-Submitter:", StringComparison.OrdinalIgnoreCase);
        // TLS 报告本身不再触发 TLS-RPT 事件，避免报告投递失败形成反馈循环。
        Task RecordTlsEventAsync(
            string mxHost,
            string policyType,
            string policyString,
            string resultType,
            string? failureReason) =>
            suppressTlsReporting
                ? Task.CompletedTask
                : transportSecurity.RecordEventAsync(
                    domain, mxHost, policyType, policyString, resultType, failureReason, cancellationToken);
        var profile = await OutboundDeliveryProfile.ResolveAsync(dbFactory, job, cancellationToken, configurationCache);
        var useRelay = relaySettings is not null && (await relaySettings.ReadAsync(cancellationToken)).SendEnabled;
        var stsPolicy = await transportSecurity.ResolveMtaStsAsync(domain, cancellationToken);
        using var heavyLease = resources?.AdaptiveOptions.Enabled == true
            ? await resources.HeavyBudget.AcquireAsync(HeavyOperationRole.Outbound, cancellationToken) : null;
        using var message = await OutboundMessage.LoadAndSignAsync(content, job, dbFactory, srs, cancellationToken, persistent: true);
        heavyLease?.ReleaseHeavy();
        var result = await DeliverAcrossMxAsync(hosts, async host =>
        {
            // DANE 只有在 MX 查询具备可信 DNSSEC 结果时才启用；否则优先使用 MTA-STS 策略。
            var danePolicy = mxDnssecAuthenticated
                ? await transportSecurity.ResolveDaneAsync(host, cancellationToken)
                : null;
            var policyType = danePolicy is not null ? "tlsa" : stsPolicy is not null ? "sts" : "no-policy-found";
            var policyString = danePolicy is not null
                ? string.Join(';', danePolicy.Associations.Select(x => x.PolicyString))
                : stsPolicy is not null
                    ? $"version: STSv1; mode: {stsPolicy.Mode}; mx: {string.Join(',', stsPolicy.MxPatterns)}"
                    : string.Empty;
            if (danePolicy is null && stsPolicy is not null && !stsPolicy.MatchesMx(host))
            {
                // enforce 模式必须阻断不匹配的 MX；testing 模式只记录事件并继续尝试。
                await RecordTlsEventAsync(
                    host, "sts", policyString, "validation-failure",
                    "MX host does not match the MTA-STS policy.");
                if (stsPolicy.Mode == "enforce")
                {
                    return DeliveryResult.Temporary("MX host does not match the enforced MTA-STS policy.", host, new DeliveryDiagnostic("TLS", DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: "mta-sts-policy"));
                }
            }
            string? remoteAddress = null;
            string? tlsProtocol = null;
            string? tlsCipherSuite = null;
            DeliveryResult? accepted = null;
            try
            {
                var deliverySecurity = danePolicy is not null || stsPolicy?.Mode == "enforce"
                    ? SecureSocketOptions.StartTls
                    : DeliverySecurity;
                // Testing-mode TLS reports need the validation result of each handshake.
                var allowConnectionReuse = !useRelay && stsPolicy?.Mode != "testing";
                // A hostname can keep its MX identity while its A/AAAA route changes.
                // Resolve on every attempt and isolate idle sockets by that route too.
                var remoteAddresses = useRelay ? null : await Dns.GetHostAddressesAsync(host, cancellationToken);
                var poolKey = System.Text.Json.JsonSerializer.Serialize(new
                {
                    domain, Host = host.ToLowerInvariant(), Port = DeliveryPort,
                    profile.HeloName,
                    Source = profile.SourceAddresses.Select(x => x.ToString()).ToArray(),
                    Route = remoteAddresses?.Select(x => x.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                    policyType, policyString, Mode = stsPolicy?.Mode, deliverySecurity
                });
                using var lease = connectionPool?.Rent(poolKey, allowConnectionReuse)
                    ?? new SmtpConnectionPool.Lease(null,
                        new SmtpConnectionPool.Entry(poolKey, new RecipientSmtpClient(), DateTimeOffset.UtcNow), false);
                var client = lease.Client;
                var recipientClient = client as RecipientSmtpClient;
                if (recipientClient is not null)
                {
                    recipientClient.CollectRecipientFailures = rejected is not null;
                    recipientClient.Rejected.Clear();
                }
                rejected?.Clear();
                client.Timeout = 60_000;
                client.LocalDomain = profile.HeloName;
                SslPolicyErrors? testingPolicyErrors = null;
                if (danePolicy is not null)
                {
                    client.ServerCertificateValidationCallback = (_, certificate, chain, errors) =>
                        TransportSecurityPolicyService.ValidateDaneCertificate(certificate, chain, errors, danePolicy);
                }
                else if (stsPolicy?.Mode == "testing")
                {
                    client.ServerCertificateValidationCallback = (_, _, _, errors) =>
                    {
                        testingPolicyErrors = errors;
                        return true;
                    };
                }
                logger.LogInformation(
                    "Direct MX delivery job {JobId} connecting to {Host}:{Port} for recipient={Recipient}, security={Security}, helo={HeloName}, sourceIps={SourceIps}.",
                    job.Id,
                    host,
                    DeliveryPort,
                    job.Recipient,
                    deliverySecurity,
                    profile.HeloName,
                    useRelay ? "relay-assigned" : string.Join(',', profile.SourceAddresses.Select(x => x.ToString())));
                await using var relayConnection = useRelay
                    ? await (relay ?? throw new IOException("Relay process is not available."))
                        .OpenOutboundAsync(host, cancellationToken)
                    : null;
                using (PerformanceTelemetry.Stage("smtp.connect-and-tls"))
                {
                if (lease.Reused)
                {
                    remoteAddress = lease.RemoteAddress;
                    await client.NoOpAsync(cancellationToken);
                }
                else if (relayConnection is not null)
                {
                    await client.ConnectAsync(relayConnection.Stream, host, DeliveryPort, deliverySecurity, cancellationToken);
                    remoteAddress = $"{relayConnection.RemoteAddress}（中继出口 {relayConnection.SourceAddress}）";
                }
                else
                {
                    remoteAddress = (await OutboundDeliveryProfile.ConnectAsync(
                        client, host, DeliveryPort, deliverySecurity,
                        profile.SourceAddresses, cancellationToken, remoteAddresses)).ToString();
                }
                }
                if (client.IsSecure)
                {
                    tlsProtocol = client.SslProtocol.ToString();
                    tlsCipherSuite = client.SslCipherSuite.ToString();
                }
                var peer = new Peer(client.IsSecure, client.Capabilities.HasFlag(MailKit.Net.Smtp.SmtpCapabilities.Pipelining));
                string response;
                var recipients = selectRecipients();
                if (recipients.Length == 0) throw new OperationCanceledException("All recipient leases were lost.");
                var sender = ParseEnvelopeSender(job.Sender);
                var addresses = recipients.Select(MailboxAddress.Parse).ToArray();
                try
                {
                    response = await PerformanceTelemetry.MeasureAsync("smtp.send-and-peer-response", () => client.SendAsync(
                        message, sender, addresses, cancellationToken));
                    accepted = DeliveryResult.Success(response, $"{host}:{DeliveryPort}", new DeliveryDiagnostic("SMTP", RemoteAddress: remoteAddress, SmtpStatusCode: "250", TlsProtocol: tlsProtocol, TlsCipherSuite: tlsCipherSuite, DurationMilliseconds: stopwatch.ElapsedMilliseconds, SessionSummary: response));
                }
                catch (Exception error) when (error is not SmtpCommandException)
                {
                    logger.LogWarning(error, "Unconfirmed SMTP outcome for job {JobId} via {Host}. Suppressing immediate MX failover.", job.Id, host);
                    return DeliveryResult.Temporary("451 4.4.2 SMTP outcome unknown. Delivery may have been accepted.",
                        $"{host}:{DeliveryPort}", new DeliveryDiagnostic("SMTP", RemoteAddress: remoteAddress,
                            DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: "smtp-ambiguous"));
                }
                finally
                {
                    if (rejected is not null && recipientClient is not null)
                        foreach (var failure in recipientClient.Rejected)
                        {
                            var diagnostic = new DeliveryDiagnostic("SMTP", RemoteAddress: remoteAddress,
                                SmtpStatusCode: ((int)failure.Value.StatusCode).ToString(),
                                EnhancedStatusCode: ExtractEnhancedStatusCode(failure.Value.Response),
                                FailureCategory: "recipient-rejected", SessionSummary: failure.Value.Response);
                            rejected[failure.Key] = (int)failure.Value.StatusCode >= 500
                                ? DeliveryResult.Permanent(failure.Value.Response, host, diagnostic)
                                : DeliveryResult.Temporary(failure.Value.Response, host, diagnostic);
                        }
                }
                if (!useRelay)
                {
                    _mx.Put((domain, host), peer, 320 + 2L * (domain.Length + host.Length), 120);
                }
                if (!allowConnectionReuse || connectionPool?.Enabled != true)
                    await client.DisconnectAsync(true, cancellationToken);
                await RecordTlsEventAsync(
                    host,
                    policyType,
                    policyString,
                    testingPolicyErrors is not null and not SslPolicyErrors.None
                        ? "certificate-not-trusted"
                        : "success",
                    testingPolicyErrors?.ToString());
                logger.LogInformation(
                    "Direct MX delivery job {JobId} succeeded via {Host}:{Port}: recipient={Recipient}, response={Response}.",
                    job.Id,
                    host,
                    DeliveryPort,
                    job.Recipient,
                    response);
                if (allowConnectionReuse && connectionPool?.Enabled == true) lease.MarkSuccessful(remoteAddress);
                return accepted;
            }
            catch (Exception exception) when (accepted is not null)
            {
                logger.LogWarning(exception, "Post-acceptance cleanup failed for job {JobId} via {Host}. Retaining SMTP success.", job.Id, host);
                return accepted;
            }
            catch (SmtpCommandException exception)
            {
                // 单个 MX 的 5xx 通常代表该主机明确拒绝本次投递，直接返回永久失败。
                await RecordTlsEventAsync(host, policyType, policyString, "smtp-error", exception.Message);
                logger.LogWarning(
                    exception,
                    "MX host {Host}:{Port} rejected delivery job {JobId}: sender={Sender}, recipient={Recipient}.",
                    host,
                    DeliveryPort,
                    job.Id,
                    job.Sender,
                    job.Recipient);
                if ((int)exception.StatusCode >= 500)
                {
                    return DeliveryResult.Permanent(exception.Message, $"{host}:{DeliveryPort}", new DeliveryDiagnostic("SMTP", RemoteAddress: remoteAddress, SmtpStatusCode: ((int)exception.StatusCode).ToString(), EnhancedStatusCode: ExtractEnhancedStatusCode(exception.Message), TlsProtocol: tlsProtocol, TlsCipherSuite: tlsCipherSuite, DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: "smtp-permanent", SessionSummary: exception.Message));
                }

                return DeliveryResult.Temporary(exception.Message, $"{host}:{DeliveryPort}", new DeliveryDiagnostic("SMTP", RemoteAddress: remoteAddress, SmtpStatusCode: ((int)exception.StatusCode).ToString(), EnhancedStatusCode: ExtractEnhancedStatusCode(exception.Message), TlsProtocol: tlsProtocol, TlsCipherSuite: tlsCipherSuite, DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: "smtp-temporary", SessionSummary: exception.Message));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var resultType = exception switch
                {
                    System.Security.Authentication.AuthenticationException => "certificate-not-trusted",
                    NotSupportedException when exception.Message.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase)
                        => "starttls-not-supported",
                    _ => "validation-failure"
                };
                await RecordTlsEventAsync(host, policyType, policyString, resultType, exception.Message);
                logger.LogWarning(
                    exception,
                    "MX host {Host}:{Port} failed delivery job {JobId}: sender={Sender}, recipient={Recipient}.",
                    host,
                    DeliveryPort,
                    job.Id,
                    job.Sender,
                    job.Recipient);
                var stage = exception is System.Security.Authentication.AuthenticationException
                    || exception is NotSupportedException && exception.Message.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase)
                    ? "TLS" : "CONNECT";
                return DeliveryResult.Temporary(exception.Message, $"{host}:{DeliveryPort}", new DeliveryDiagnostic(stage, DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: resultType, SessionSummary: exception.Message));
            }
        }, () => DeliveryResult.Temporary("No MX host accepted the message.", diagnostic: new DeliveryDiagnostic("CONNECT", DurationMilliseconds: stopwatch.ElapsedMilliseconds, FailureCategory: "mx-exhausted")));
        return result.Diagnostic is { } selectedDiagnostic
            ? result with { Diagnostic = selectedDiagnostic with { Route = useRelay ? "Relay" : "DirectMx" } }
            : result;
    }

    internal static async Task<DeliveryResult> DeliverAcrossMxAsync(
        IReadOnlyList<string> hosts,
        Func<string, Task<DeliveryResult>> deliverToHost,
        Func<DeliveryResult> noHostsResult)
    {
        DeliveryResult? lastResult = null;
        foreach (var host in hosts)
        {
            var result = await deliverToHost(host);
            if (result.Succeeded || result.PermanentFailure || result.Diagnostic?.FailureCategory == "smtp-ambiguous") return result;
            lastResult = result;
        }
        return lastResult ?? noHostsResult();
    }

}

internal sealed record OutboundDeliveryProfile(
    string HeloName,
    IReadOnlyList<IPAddress> SourceAddresses)
{
    public static async Task<OutboundDeliveryProfile> ResolveAsync(
        IDbContextFactory<MailDbContext> dbFactory,
        DeliveryJob job,
        CancellationToken cancellationToken,
        ConfigurationSnapshotCache? cache = null)
    {
        if (cache is not null)
            return await cache.GetAsync($"outbound-profile:{job.RouteDomainId}:{job.Sender}", ConfigurationScopes.Routing,
                async token => (await ResolveAsync(dbFactory, job, token), 1024L), cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Domains.AsNoTracking();
        MailDomain? domain = job.RouteDomainId is { } routeDomainId
            ? await query.SingleOrDefaultAsync(x => x.Id == routeDomainId, cancellationToken)
            : null;
        if (domain is null && AddressParser.TrySplit(job.Sender, out _, out var senderDomain))
        {
            domain = await query.SingleOrDefaultAsync(x => x.Name == senderDomain, cancellationToken);
        }

        var heloName = domain is null
            ? "mail.localhost"
            : FirstNonEmpty(domain.SmtpHostName, domain.MailHostName, $"mail.{domain.Name}")!;
        var sourceAddresses = domain?.OutboundIpAddresses?
            .Split(['\r', '\n', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => IPAddress.TryParse(value, out var address) ? address : null)
            .Where(address => address is not null)
            .Cast<IPAddress>()
            .DistinctBy(address => address.ToString(), StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];
        return new OutboundDeliveryProfile(heloName, sourceAddresses);
    }

    public static async Task<IPAddress> ConnectAsync(
        SmtpClient client,
        string host,
        int port,
        SecureSocketOptions options,
        IReadOnlyList<IPAddress> sourceAddresses,
        CancellationToken cancellationToken,
        IReadOnlyList<IPAddress>? resolvedAddresses = null)
    {
        var remoteAddresses = resolvedAddresses ?? await Dns.GetHostAddressesAsync(host, cancellationToken);
        Exception? lastException = null;
        foreach (var sourceAddress in sourceAddresses.Cast<IPAddress?>().Append(null))
        {
            foreach (var remoteAddress in remoteAddresses.Where(x => sourceAddress is null || x.AddressFamily == sourceAddress.AddressFamily))
            {
                var socket = new Socket(remoteAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    if (sourceAddress is not null) socket.Bind(new IPEndPoint(sourceAddress, 0));
                    await socket.ConnectAsync(new IPEndPoint(remoteAddress, port), cancellationToken);
                    await client.ConnectAsync(socket, host, port, options, cancellationToken);
                    return remoteAddress;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    lastException = exception;
                    socket.Dispose();
                }
            }
        }
        throw new IOException($"All IP addresses for MX host {host} failed.", lastException);
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

}

internal static class OutboundMessage
{
    private sealed record SignerEntry(DkimSigner Signer);
    private static readonly Microsoft.Extensions.Caching.Memory.MemoryCache Signers = new(
        new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions { SizeLimit = 256 });
    private static readonly object SignerGate = new();
    private static SignerEntry GetSigner(MailDomain domain)
    {
        var file = new FileInfo(domain.DkimPrivateKeyPath!);
        var key = (domain.Id, domain.Name, domain.DkimSelector, file.FullName, file.LastWriteTimeUtc, file.Length);
        lock (SignerGate)
        {
            if (Signers.TryGetValue(key, out var value)) return (SignerEntry)value!;
            var entry = new SignerEntry(new DkimSigner(file.FullName, domain.Name, domain.DkimSelector!)
            {
                SignatureAlgorithm = DkimSignatureAlgorithm.RsaSha256,
                AgentOrUserIdentifier = $"@{domain.Name}"
            });
            using var cached = Signers.CreateEntry(key);
            cached.Value = entry;
            cached.Size = 1;
            cached.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            return entry;
        }
    }
    public static Task<MimeMessage> LoadAndSignAsync(
        Stream content,
        string sender,
        IDbContextFactory<MailDbContext> dbFactory,
        CancellationToken cancellationToken) =>
        LoadAndSignAsync(content, sender, null, dbFactory, null, cancellationToken);

    public static Task<MimeMessage> LoadAndSignAsync(
        Stream content,
        DeliveryJob job,
        IDbContextFactory<MailDbContext> dbFactory,
        SrsService srs,
        CancellationToken cancellationToken,
        bool persistent = false) =>
        LoadAndSignAsync(content, job.Sender, job, dbFactory, srs, cancellationToken, persistent);

    private static async Task<MimeMessage> LoadAndSignAsync(
        Stream content,
        string sender,
        DeliveryJob? job,
        IDbContextFactory<MailDbContext> dbFactory,
        SrsService? srs,
        CancellationToken cancellationToken,
        bool persistent = false)
    {
        using var performance = PerformanceTelemetry.Stage("mime.parse-and-sign");
        var message = await MimeMessage.LoadAsync(content, persistent, cancellationToken);
        message.Headers.RemoveAll(HeaderId.ReturnPath);
        if (message.MessageId is null && job?.Message?.InternetMessageId is { } storedMessageId)
            message.MessageId = storedMessageId;
        var hasSenderDomain = AddressParser.TrySplit(sender, out _, out var domainName);
        var hasForwardingTrace = job?.OriginRuleId is not null && job.ForwardDepth > 0 && srs is not null;
        if (!hasSenderDomain && !hasForwardingTrace)
        {
            return message;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (hasForwardingTrace)
        {
            message.MessageId ??= MimeUtils.GenerateMessageId();
            message.Headers.Add(
                SrsService.ForwardingTraceHeader,
                srs!.CreateForwardingTrace(db, job!.OriginRuleId!.Value, job.ForwardDepth, message.MessageId));
            await db.SaveChangesAsync(cancellationToken);
        }

        if (!hasSenderDomain) return message;
        var domain = await db.Domains.SingleOrDefaultAsync(x => x.Name == domainName, cancellationToken);
        if (domain is null
            || string.IsNullOrWhiteSpace(domain.DkimSelector)
            || string.IsNullOrWhiteSpace(domain.DkimPrivateKeyPath)
            || !File.Exists(domain.DkimPrivateKeyPath))
        {
            return message;
        }

        var signer = GetSigner(domain);
        // Prepare once for the least-capable MX before signing. A fallback server
        // without 8BITMIME must not force a body re-encoding after DKIM signing.
        message.Prepare(EncodingConstraint.SevenBit);
        lock (signer) signer.Signer.Sign(
            message,
            [
                HeaderId.From,
                HeaderId.To,
                HeaderId.Cc,
                HeaderId.Subject,
                HeaderId.Date,
                HeaderId.MessageId,
                HeaderId.MimeVersion,
                HeaderId.ContentType
            ]);
        return message;
    }
}
