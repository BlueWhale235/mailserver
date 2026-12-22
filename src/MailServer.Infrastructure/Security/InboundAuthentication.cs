using DnsClient;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using System.Net;
using System.Net.Sockets;

namespace MailServer.Infrastructure;

internal sealed record AuthResult(string Spf, string Dkim, string Dmarc)
{
    internal string Header(string host) =>
        $"Authentication-Results: {host}; spf={Spf}; dkim={Dkim}; dmarc={Dmarc}\r\n";
}

// Passive evaluation: never let incoming Authentication-Results authorize an action.
// Unsupported SPF mechanisms and unresolvable alignment are not treated as a pass.
public sealed class InboundAuthentication
{
    private readonly Func<string, QueryType, CancellationToken, Task<string[]>> _query;
    internal InboundAuthentication(Func<string, QueryType, CancellationToken, Task<string[]>> query) => _query = query;
    public InboundAuthentication(LookupClient client) : this(async (name, type, token) =>
    {
        var answer = await client.QueryAsync(name + ".", type, cancellationToken: token);
        if (answer.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain) return [];
        if (answer.HasError) throw new IOException("DNS failure.");
        return type switch
        {
            QueryType.TXT => answer.Answers.TxtRecords().Select(x => string.Concat(x.Text)).ToArray(),
            QueryType.MX => answer.Answers.MxRecords().Select(x => x.Exchange.Value.TrimEnd('.')).ToArray(),
            QueryType.A => answer.Answers.ARecords().Select(x => x.Address.ToString()).ToArray(),
            _ => answer.Answers.AaaaRecords().Select(x => x.Address.ToString()).ToArray()
        };
    }) { }

    private static bool ValidDomain(string value) => value.Length is > 0 and <= 253 && value.Contains('.') &&
        value.Split('.').All(label => label.Length is > 0 and <= 63 &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));

    internal async Task<string> CheckSpfAsync(IPAddress source, string domain, CancellationToken token)
    {
        if (source.IsIPv4MappedToIPv6) source = source.MapToIPv4();
        var budget = 11;
        async Task<string[]> Resolve(string name, QueryType type)
        {
            if (--budget < 0 || !ValidDomain(name)) throw new FormatException();
            return await _query(name, type, token);
        }

        async Task<string> Evaluate(string name)
        {
            var records = (await Resolve(name, QueryType.TXT)).Where(r =>
                r.Equals("v=spf1", StringComparison.OrdinalIgnoreCase) || r.StartsWith("v=spf1 ", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (records.Length == 0) return "none";
            if (records.Length > 1) return "permerror";
            string? redirect = null;
            foreach (var term in records[0].ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                var mechanism = term[0] is '-' or '+' or '~' or '?' ? term[1..] : term;
                if (mechanism.StartsWith("redirect="))
                {
                    if (redirect != null) return "permerror";
                    redirect = mechanism[9..];
                    continue;
                }
                if (mechanism.StartsWith("exp=")) continue;
                var parts = mechanism.Split(':', 2);
                var target = parts.Length == 2 ? parts[1] : name;
                bool match;
                switch (parts[0])
                {
                    case "all": match = parts.Length == 1; break;
                    case "ip4": case "ip6":
                        var v4 = parts[0] == "ip4";
                        var ip = target.Split('/', 2);
                        if (parts.Length != 2 || !IPAddress.TryParse(ip[0], out var address) ||
                            v4 != (address.AddressFamily == AddressFamily.InterNetwork)) return "permerror";
                        var bits = ip.Length == 2 ? int.Parse(ip[1], System.Globalization.CultureInfo.InvariantCulture) : v4 ? 32 : 128;
                        match = new System.Net.IPNetwork(address, bits).Contains(source);
                        break;
                    case "include":
                        var child = await Evaluate(target);
                        if (child is "temperror" or "permerror" or "none") return child == "none" ? "permerror" : child;
                        match = child == "pass";
                        break;
                    case "a": case "mx":
                        var hosts = parts[0] == "a" ? new[] { target } : await Resolve(target, QueryType.MX);
                        var type = source.AddressFamily == AddressFamily.InterNetwork ? QueryType.A : QueryType.AAAA;
                        match = false;
                        foreach (var host in hosts)
                            if ((await Resolve(host, type)).Any(a => IPAddress.Parse(a).Equals(source))) { match = true; break; }
                        break;
                    default: return "permerror";
                }
                if (match) return term[0] switch { '-' => "fail", '~' => "softfail", '?' => "neutral", _ => "pass" };
            }
            if (redirect == null) return "neutral";
            var result = await Evaluate(redirect);
            return result == "none" ? "permerror" : result;
        }
        try { return ValidDomain(domain) ? await Evaluate(domain) : "none"; }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException) { return "permerror"; }
        catch (Exception ex) when (ex is IOException or DnsResponseException or SocketException or TimeoutException) { return "temperror"; }
    }

    private sealed class Locator(InboundAuthentication service) : DkimPublicKeyLocatorBase
    {
        public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector,
            CancellationToken cancellationToken = default) => throw new NotSupportedException("Use async DKIM verification.");
        public override async Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector,
            CancellationToken cancellationToken = default)
        {
            if (!ValidDomain(domain) || !ValidDomain(selector + ".test")) throw new FormatException();
            var keys = await service._query($"{selector}._domainkey.{domain}", QueryType.TXT, cancellationToken);
            if (keys.Length != 1) throw new FormatException();
            return GetPublicKey(keys[0]);
        }
    }

    internal async Task<(string Result, HashSet<string> Domains, bool SignedList)> VerifyAsync(MimeMessage message, CancellationToken token)
    {
        var verifier = new DkimVerifier(new Locator(this));
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var signedList = false;
        var result = "none";
        foreach (var signature in message.Headers.Where(h => h.Id == HeaderId.DkimSignature).Take(5))
        {
            if (result == "none") result = "fail";
            try
            {
                var tags = signature.Value.Split(';').Select(x => x.Trim().Split('=', 2)).Where(x => x.Length == 2)
                    .ToDictionary(x => x[0].Trim(), x => x[1].Trim(), StringComparer.OrdinalIgnoreCase);
                if (!tags.TryGetValue("d", out var domain) || !ValidDomain(domain) ||
                    !tags.TryGetValue("a", out var algorithm) || algorithm is not ("rsa-sha256" or "ed25519-sha256") ||
                    tags.ContainsKey("l") || !await verifier.VerifyAsync(message, signature, token)) continue;
                domains.Add(domain);
                var signed = tags["h"].Split(':', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (signed.Contains("List-Unsubscribe") && signed.Contains("List-Unsubscribe-Post") &&
                    FromDomain(message).Equals(domain, StringComparison.OrdinalIgnoreCase)) signedList = true;
            }
            catch (Exception ex) when (ex is IOException or DnsResponseException or SocketException or TimeoutException)
            { result = "temperror"; }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { }
        }
        return (domains.Count > 0 ? "pass" : result, domains, signedList);
    }

    private static string FromDomain(MimeMessage message) =>
        message.Headers.Count(h => h.Id == HeaderId.From) == 1 && message.From.Count == 1 &&
        message.From[0] is MailboxAddress from && AddressParser.TrySplit(from.Address, out _, out var domain) ? domain : "";

    internal async Task<AuthResult> EvaluateAsync(MimeMessage message, IPAddress source, string sender, string helo, CancellationToken token)
    {
        var identity = AddressParser.TrySplit(sender, out _, out var domain) ? domain : helo;
        var spf = await CheckSpfAsync(source, identity, token);
        var dkim = await VerifyAsync(message, token);
        var author = FromDomain(message);
        if (!ValidDomain(author)) return new(spf, dkim.Result, "permerror");
        try
        {
            var policies = (await _query("_dmarc." + author, QueryType.TXT, token))
                .Where(p => p.StartsWith("v=DMARC1;", StringComparison.OrdinalIgnoreCase)).ToArray();
            var aligned = (spf == "pass" && identity.Equals(author, StringComparison.OrdinalIgnoreCase)) || dkim.Domains.Contains(author);
            var verdict = policies.Length switch
            {
                0 => "none",
                > 1 => "permerror",
                _ when aligned => "pass",
                _ when spf == "temperror" || dkim.Result == "temperror" => "temperror",
                _ => "fail"
            };
            return new(spf, dkim.Result, verdict);
        }
        catch (Exception ex) when (ex is IOException or DnsResponseException or SocketException or TimeoutException)
        { return new(spf, dkim.Result, "temperror"); }
    }
}
