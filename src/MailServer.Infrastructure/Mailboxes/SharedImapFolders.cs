using MailServer.Domain;
using Microsoft.EntityFrameworkCore;

namespace MailServer.Infrastructure;

public sealed partial class MailboxService
{
    public const string SharedImapPrefix = "#shared/";

    private static IQueryable<Mailbox> SharedImapFolders(MailDbContext db, long memberId)
    {
        var owners = db.SharedMailboxMembers.Where(x => x.MemberAccountId == memberId && x.MemberAccount.IsEnabled
            && x.SharedAccount.IsEnabled && x.SharedAccount.Domain.IsActive).Select(x => x.SharedAccountId);
        return db.Mailboxes.AsNoTracking().Where(x => owners.Contains(x.AccountId));
    }

    private static string SubscriptionExclusion(long memberId, long folderId) => $"imap.shared.hidden.{memberId}.{folderId}";

    private static string SharedPath(string local, string domain, string name) =>
        SharedImapPrefix + local.Replace("%", "%25").Replace("/", "%2F") + "@" + domain + "/" + name;

    private static SharedImapFolder DescribeShared(Mailbox folder) => new(folder.AccountId,
        SharedPath(folder.Account.LocalPart, folder.Account.Domain.Name, folder.Name),
        new MailboxSummary(folder.Id, folder.Name, folder.MessageCount, folder.UnseenCount,
            folder.UidValidity, folder.UidNext, folder.HighestModSeq));

    public async Task<IReadOnlyList<SharedImapFolder>> ListSharedImapFoldersAsync(long memberId, bool subscribedOnly, CancellationToken token)
    {
        await using var db = await dbFactory.CreateDbContextAsync(token);
        var rows = await SharedImapFolders(db, memberId).Include(x => x.Account).ThenInclude(x => x.Domain)
            .OrderBy(x => x.Account.LocalPart).ThenBy(x => x.Name).ToListAsync(token);
        if (subscribedOnly && rows.Count > 0)
        {
            var prefix = $"imap.shared.hidden.{memberId}.";
            var hidden = (await db.SystemSettings.Where(x => x.Key.StartsWith(prefix)).Select(x => x.Key).ToListAsync(token)).ToHashSet();
            rows.RemoveAll(x => hidden.Contains(SubscriptionExclusion(memberId, x.Id)));
        }
        return rows.Select(DescribeShared).ToArray();
    }

    public async Task<SharedImapFolder?> FindSharedImapFolderAsync(long memberId, string path, CancellationToken token)
    {
        if (!path.StartsWith(SharedImapPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var separator = path.IndexOf('/', SharedImapPrefix.Length);
        if (separator < 0 || separator + 1 == path.Length) return null;
        var address = Uri.UnescapeDataString(path[SharedImapPrefix.Length..separator]);
        if (!AddressParser.TrySplit(address, out var local, out var domain)) return null;
        var name = MailboxNames.Normalize(path[(separator + 1)..]);
        await using var db = await dbFactory.CreateDbContextAsync(token);
        // Older accounts may already own a folder with this exact name.
        if (await db.Mailboxes.AnyAsync(x => x.AccountId == memberId && x.Name == path, token)) return null;
        var folder = await SharedImapFolders(db, memberId).Include(x => x.Account).ThenInclude(x => x.Domain)
            .SingleOrDefaultAsync(x => x.Name == name && x.Account.LocalPart == local && x.Account.Domain.Name == domain, token);
        return folder is null ? null : DescribeShared(folder);
    }

    public async Task SetSharedImapSubscriptionAsync(long memberId, string path, bool subscribed, CancellationToken token)
    {
        var folder = await FindSharedImapFolderAsync(memberId, path, token) ?? throw new KeyNotFoundException("Mailbox not found.");
        await using var db = await dbFactory.CreateDbContextAsync(token);
        var key = SubscriptionExclusion(memberId, folder.Folder.Id);
        var hidden = await db.SystemSettings.SingleOrDefaultAsync(x => x.Key == key, token);
        if (subscribed && hidden is not null) db.Remove(hidden);
        if (!subscribed && hidden is null) db.SystemSettings.Add(new SystemSetting { Key = key, Value = "true" });
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException)
        {
            if (await db.SystemSettings.AnyAsync(x => x.Key == key, token) == subscribed) throw;
        }
    }
}
