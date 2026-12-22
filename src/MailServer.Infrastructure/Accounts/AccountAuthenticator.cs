using MailServer.Domain;
using Microsoft.EntityFrameworkCore;

namespace MailServer.Infrastructure;

public sealed class AccountAuthenticator(
    IDbContextFactory<MailDbContext> dbFactory,
    ICredentialService credentials,
    AccountLoginCache? loginCache = null) : IAccountAuthenticator
{
    public async Task<long?> AuthenticateMailboxAsync(string address, string password, CancellationToken cancellationToken)
    {
        if (!AddressParser.TrySplit(address, out var localPart, out var domain))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var key = $"account_login:{localPart}@{domain}";
        var cached = loginCache?.Read(key);
        if (cached?.Account is { } hit)
        {
            if (!credentials.VerifyPassword(hit.PasswordHash, password, out var upgrade)) return null;
            if (upgrade is null) return hit.AccountId;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var lookup = db.Accounts.AsNoTracking()
            .Where(x => x.LocalPart == localPart && x.Domain.Name == domain && x.IsEnabled && x.Domain.IsActive)
            .Select(x => new { x.Id, x.DomainId, x.PasswordHash });
        var account = await lookup.SingleOrDefaultAsync(cancellationToken);
        if (account is null || !credentials.VerifyPassword(account.PasswordHash, password, out var upgradedHash))
        {
            return null;
        }

        if (upgradedHash is not null)
        {
            if (!await UpgradeHashAsync(db, account.Id, account.DomainId, account.PasswordHash, upgradedHash, cancellationToken))
            {
                var current = await lookup.SingleOrDefaultAsync(cancellationToken);
                if (current?.Id != account.Id || !credentials.VerifyPassword(current.PasswordHash, password, out _))
                    return null;
            }
        }
        else if (cached?.Generation is { } generation)
        {
            loginCache!.Store(key, generation, new(account.Id, account.PasswordHash));
        }

        return account.Id;
    }

    private async Task<bool> UpgradeHashAsync(MailDbContext db, long accountId, long domainId,
        string previousHash, string hash, CancellationToken token)
    {
        var query = db.Accounts.Where(x => x.Id == accountId && x.DomainId == domainId
            && x.IsEnabled && x.PasswordHash == previousHash
            && db.Domains.Any(domain => domain.Id == domainId && domain.IsActive));
        if (db.Database.IsRelational())
        {
            using var gate = loginCache is null ? null : await loginCache.LockForInvalidationAsync(token);
            if (gate is not null) loginCache!.Invalidate([accountId], []);
            // A concurrent reset may already have replaced the hash verified above.
            return await query.ExecuteUpdateAsync(set => set.SetProperty(x => x.PasswordHash, hash), token) == 1;
        }

        var tracked = await query.SingleOrDefaultAsync(token);
        if (tracked is null) return false;
        tracked.PasswordHash = hash;
        await db.SaveChangesAsync(token);
        return true;
    }

    public async Task<long?> ResolveMailboxIdentityAsync(string address, CancellationToken cancellationToken)
    {
        if (!AddressParser.TrySplit(address, out var localPart, out var domain)) return null;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts
            .Where(x => x.LocalPart == localPart && x.Domain.Name == domain && x.IsEnabled && x.Domain.IsActive)
            .Select(x => (long?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
    }
}

internal static class AddressParser
{
    public static bool TrySplit(string address, out string localPart, out string domain)
    {
        var normalized = address.Trim().Trim('<', '>');
        var index = normalized.LastIndexOf('@');
        if (index <= 0 || index == normalized.Length - 1 || normalized.Length > 320)
        {
            localPart = string.Empty;
            domain = string.Empty;
            return false;
        }

        localPart = normalized[..index].ToLowerInvariant();
        domain = normalized[(index + 1)..].TrimEnd('.').ToLowerInvariant();
        return localPart.Length <= 128 && domain.Length <= 255;
    }

    public static string NormalizeEnvelope(string address)
    {
        if (!TrySplit(address, out _, out var domain)) throw new FormatException("Invalid envelope address.");
        var value = address.Trim().Trim('<', '>');
        return value[..value.LastIndexOf('@')] + "@" + domain;
    }

    public static string Normalize(string address)
    {
        if (!TrySplit(address, out var localPart, out var domain))
        {
            throw new FormatException($"Invalid email address: {address}");
        }

        return $"{localPart}@{domain}";
    }
}
