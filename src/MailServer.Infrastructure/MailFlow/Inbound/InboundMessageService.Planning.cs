using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MimeKit;

namespace MailServer.Infrastructure;

public sealed partial class InboundMessageService
{
    // Each retry builds a new plan. Rules can differ for two paths to the same account,
    // so keep the original RCPT set in the key until the first successful delivery wins.
    private sealed class DeliveryPlan
    {
        public Dictionary<string, MailAccount?> Routes { get; } = new(StringComparer.Ordinal);
        public Dictionary<(long Account, string Originals), MailRuleMatch?> Incoming { get; } = [];
        public MailAccount? SentOwner { get; set; }
        public MailRuleMatch? Outgoing { get; set; }
        public long? SenderDomainId { get; set; }
        public Dictionary<long, MailPreferences> Preferences { get; set; } = [];
        public Dictionary<(long Account, string Name), Mailbox> Folders { get; } = [];
        public HashSet<long>? LockIds { get; set; }

        public MailPreferences? Preference(long account) => Preferences.GetValueOrDefault(account);

        public Mailbox? Folder(long account, string name) => Folders.GetValueOrDefault((account, name));
    }

    private static (long, string) DeliveryKey(long account, IReadOnlyList<string> originals) =>
        (account, string.Join("\n", originals));

    private IEnumerable<string> ForwardTargets(MailRuleMatch match) => match.Actions
        .Where(x => x.Kind == MailRuleActionKind.ForwardTo).SelectMany(x => x.Values)
        .Select(AddressParser.Normalize).Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(Math.Clamp(_forwardingOptions.MaxTargetsPerRule, 1, 100));

    private async Task PlanDeliveriesAsync(MailDbContext db, DeliveryPlan plan,
        IReadOnlyList<ExpandedRecipient> recipients, long? sentOwnerId, MimeMessage message,
        InboundEnvelope envelope, long size, DateTimeOffset at, int depth, CancellationToken token)
    {
        using var stage = PerformanceTelemetry.Stage("routing.plan");
        var queue = new Queue<(MailAccount Account, string[] Originals, int Depth)>();
        foreach (var group in recipients.Where(x => x.Account is not null).GroupBy(x => x.Account!.Id))
            queue.Enqueue((group.First().Account!, group.Select(x => x.OriginalAddress)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), depth));

        var scheduled = new HashSet<string>(StringComparer.Ordinal);
        async Task AddTargetsAsync(MailRuleMatch? match, int targetDepth)
        {
            if (match is null || targetDepth > Math.Clamp(_forwardingOptions.MaxHops, 1, 20)) return;
            var targets = ForwardTargets(match).Where(scheduled.Add).ToArray();
            await ResolveBatchAsync(db, plan, targets, token);
            foreach (var address in targets)
                if (plan.Routes[address] is { } account)
                    queue.Enqueue((account, [address], targetDepth));
        }

        if (sentOwnerId is { } id)
        {
            plan.SentOwner = await db.Accounts.Include(x => x.Domain)
                .SingleOrDefaultAsync(x => x.Id == id && x.IsEnabled && x.Domain.IsActive, token);
            if (plan.SentOwner is { } sender)
            {
                var facts = MailRuleService.BuildFacts(message, envelope.Sender, envelope.Recipients, size, at);
                plan.Outgoing = await rules.MatchAsync(sender.DomainId, MailRuleDirection.Outgoing, facts, token);
                await AddTargetsAsync(plan.Outgoing, depth + 1);
            }
        }
        if (recipients.Any(x => x.Account is null && x.RelayDomainId is null)
            || plan.Outgoing?.Actions.Any(x => x.Kind == MailRuleActionKind.ForwardTo) == true)
            plan.SenderDomainId = await ResolveOutboundRouteDomainIdAsync(db, envelope.Sender, token);

        while (queue.TryDequeue(out var item))
        {
            var key = DeliveryKey(item.Account.Id, item.Originals);
            if (plan.Incoming.ContainsKey(key)) continue;
            var facts = MailRuleService.BuildFacts(message, envelope.Sender, item.Originals, size, at);
            var match = await rules.MatchAsync(item.Account.DomainId, MailRuleDirection.Incoming, facts, token);
            plan.Incoming.Add(key, match);
            await AddTargetsAsync(match, item.Depth + 1);
        }
    }

    private static async Task ResolveBatchAsync(MailDbContext db, DeliveryPlan plan,
        IEnumerable<string> addresses, CancellationToken token)
    {
        foreach (var batch in addresses.Distinct().Where(x => !plan.Routes.ContainsKey(x)).Chunk(128))
        {
            using var stage = PerformanceTelemetry.Stage("routing.resolve-batch");
            // Keep the indexed address pair together; MySQL cannot translate a string-array parameter.
            var direct = await db.Accounts.Include(x => x.Domain)
                .Where(x => x.IsEnabled && x.Domain.IsActive)
                .WhereAny(batch, address =>
                {
                    var at = address.LastIndexOf('@');
                    var local = address[..at];
                    var domain = address[(at + 1)..];
                    return x => x.Domain.Name == domain && x.LocalPart == local;
                })
                .ToListAsync(token);
            foreach (var account in direct)
                plan.Routes[AddressParser.Normalize($"{account.LocalPart}@{account.Domain.Name}")] = account;
            var missing = batch.Where(x => !plan.Routes.ContainsKey(x)).ToArray();
            if (missing.Length == 0) continue;
            var aliases = await db.Aliases.Where(x => x.IsEnabled && x.Domain.IsActive
                    && x.Mode != MailAliasMode.Disabled && x.TargetAccountId != null
                    && x.TargetAccount!.IsEnabled && x.TargetAccount.Domain.IsActive)
                .WhereAny(missing, address =>
                {
                    var at = address.LastIndexOf('@');
                    var local = address[..at];
                    var domain = address[(at + 1)..];
                    return x => x.Domain.Name == domain && x.SourceLocalPart == local;
                })
                .Select(x => new { x.SourceLocalPart, x.Domain.Name, Account = x.TargetAccount!,
                    TargetDomain = x.TargetAccount!.Domain }).ToListAsync(token);
            foreach (var alias in aliases)
                plan.Routes.TryAdd(AddressParser.Normalize($"{alias.SourceLocalPart}@{alias.Name}"), alias.Account);
            foreach (var address in missing) plan.Routes.TryAdd(address, null);
        }
    }

    private static async Task RevalidateAccountsAsync(MailDbContext db, CancellationToken token)
    {
        using var stage = PerformanceTelemetry.Stage("routing.revalidate");
        var tracked = db.ChangeTracker.Entries<MailAccount>().ToDictionary(x => x.Entity.Id);
        var refreshed = new HashSet<long>();
        foreach (var ids in tracked.Keys.Chunk(256))
        {
            var accounts = await db.Accounts.AsNoTracking().Include(x => x.Domain)
                .Where(x => ids.Contains(x.Id) && x.IsEnabled && x.Domain.IsActive).ToListAsync(token);
            if (accounts.Count != ids.Length) throw new DeliveryConfigurationChangedException();
            foreach (var current in accounts)
            {
                var entry = tracked[current.Id];
                var account = entry.Entity;
                if (account.DomainId != current.DomainId || account.LocalPart != current.LocalPart
                    || account.Domain.Name != current.Domain.Name) throw new DeliveryConfigurationChangedException();
                entry.CurrentValues.SetValues(current);
                entry.OriginalValues.SetValues(current);
                entry.State = EntityState.Unchanged;
                if (!refreshed.Add(current.DomainId)) continue;
                var domain = db.Entry(account.Domain);
                domain.CurrentValues.SetValues(current.Domain);
                domain.OriginalValues.SetValues(current.Domain);
                domain.State = EntityState.Unchanged;
            }
        }
    }

    private static string Destination(MailRuleMatch? match, string? preferred) =>
        match?.Actions.FirstOrDefault(x => x.Kind == MailRuleActionKind.MoveToFolder)?.Values.FirstOrDefault()
            ?? preferred ?? "INBOX";

    private static IEnumerable<(long Account, string Name)> CandidateFolders(DeliveryPlan plan, MimeMessage message)
    {
        foreach (var group in plan.Incoming.GroupBy(x => x.Key.Account))
        {
            var preferred = plan.Preference(group.Key)?.Destination(message);
            foreach (var match in group)
                yield return (group.Key, Destination(match.Value, preferred));
            yield return (group.Key, "INBOX");
        }
        if (plan.SentOwner is { } owner)
        {
            yield return (owner.Id, plan.Outgoing?.TargetMailboxName ?? "Sent");
            yield return (owner.Id, "Sent");
        }
    }

    // Planning hints shorten MySQL lock discovery. The locked re-read below remains authoritative.
    private readonly BudgetCache _planning = resources?.CacheBudgets.Planning ?? new(512 << 10);

    private async Task<IDbContextTransaction> BeginDeliveryAsync(MailDbContext db, DeliveryPlan plan,
        MimeMessage message, bool retry, CancellationToken token)
    {
        using var stage = PerformanceTelemetry.Stage("mailbox.begin-delivery");
        if (!MailboxWriteCoordinator.UsesMailboxLocks(db))
            return await MailboxWriteCoordinator.BeginForMailboxesAsync(db, [], token);

        var incoming = plan.Incoming.Keys.Select(x => x.Account).Distinct().ToArray();
        var missing = new List<long>();
        foreach (var id in incoming)
            if (!retry && _planning.TryGetValue(id, out var saved) && saved is MailPreferences preference)
                plan.Preferences[id] = preference;
            else missing.Add(id);
        foreach (var item in await MailPreferences.ReadManyAsync(db, missing, token))
            plan.Preferences[item.Key] = item.Value;
        var groups = CandidateFolders(plan, message).Distinct().GroupBy(x => x.Name).ToArray();
        var ids = new HashSet<long>();
        var fallback = new HashSet<long>();
        foreach (var group in groups)
        {
            foreach (var accounts in group.Select(x => x.Account).Chunk(256))
            {
                if (retry || groups.Length > 16)
                {
                    fallback.UnionWith(accounts);
                    continue;
                }
                var name = group.Key;
                var unresolved = new List<long>();
                foreach (var id in accounts)
                    if (_planning.TryGetValue((id, name), out var saved) && saved is long folder)
                        ids.Add(folder);
                    else unresolved.Add(id);
                if (unresolved.Count == 0) continue;
                var lookup = unresolved.ToArray();
                var rows = await db.Mailboxes.Where(x => lookup.Contains(x.AccountId) && x.Name == name
                    && x.PendingDeletionJobId == null).Select(x => new { x.Id, x.AccountId }).ToListAsync(token);
                ids.UnionWith(rows.Select(x => x.Id));
                fallback.UnionWith(lookup.Except(rows.Select(x => x.AccountId)));
            }
        }
        // Missing targets, pending folder operations and retries use the conservative account lock set.
        foreach (var accounts in fallback.Chunk(256))
            ids.UnionWith(await db.Mailboxes.IgnoreQueryFilters().Where(x => accounts.Contains(x.AccountId))
                .Select(x => x.Id).ToListAsync(token));
        plan.LockIds = ids;
        return await MailboxWriteCoordinator.BeginForMailboxesAsync(db, ids, token);
    }

    private async Task LoadFoldersAsync(MailDbContext db, DeliveryPlan plan, MimeMessage message,
        CancellationToken token)
    {
        using var stage = PerformanceTelemetry.Stage("mailbox.load-targets");
        var recipients = plan.Incoming.Keys.Select(x => x.Account).Distinct().ToArray();
        plan.Preferences = await MailPreferences.ReadManyAsync(db, recipients, token);
        if (plan.LockIds != null)
            foreach (var id in recipients)
            {
                var preference = plan.Preference(id) ?? new MailPreferences([], "", null, null);
                var size = preference.AwayText.Length + (preference.LegacyBackup?.Length ?? 0)
                    + preference.Rules.Sum(r => 128 + r.Name.Length + r.Folder.Length + r.Values.Sum(v => v.Length + 24));
                if (size > 16384) continue;
                _planning.Put(id, preference, 512 + 4L * size, 20);
            }
        // Query after the lock wait using database name collation. A rename, creation or preference
        // edit can change the destination. Never allocate a UID on an unlocked replacement row.
        foreach (var group in CandidateFolders(plan, message).Distinct().GroupBy(x => x.Name))
        {
            var name = group.Key;
            foreach (var accounts in group.Select(x => x.Account).Chunk(256))
            {
                var rows = await db.Mailboxes.Where(x => accounts.Contains(x.AccountId) && x.Name == name)
                    .ToListAsync(token);
                foreach (var folder in rows)
                {
                    if (plan.LockIds is { } ids && !ids.Contains(folder.Id))
                        throw new DeliveryConfigurationChangedException();
                    plan.Folders.Add((folder.AccountId, name), folder);
                    if (plan.LockIds == null) continue;
                    _planning.Put((folder.AccountId, name), folder.Id, 256 + name.Length * 2, 30);
                }
            }
        }
    }
}
