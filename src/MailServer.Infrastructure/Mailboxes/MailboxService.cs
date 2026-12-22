using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;

namespace MailServer.Infrastructure;

/// <summary>
/// IMAP 邮箱状态服务，集中维护文件夹、UID、flag、MODSEQ 和软删除语义。
/// </summary>
public sealed partial class MailboxService(
    IDbContextFactory<MailDbContext> dbFactory,
    IMessageContentStore contentStore,
    SystemSettingsService systemSettings,
    SentCopyService sentCopies,
    IOptions<MaintenanceOptions>? maintenance = null,
    MailboxFolderManagementService? folderManagement = null,
    MailboxChangeSignal? mailboxChanges = null,
    IOptions<MessageSearchOptions>? searchOptions = null,
    ResourceRuntime? resources = null, MailDiskCache? disk = null) : IMailboxService
{
    private static long _lastUidValidity = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    // 同一邮箱的写操作需要串行化，避免 UIDNEXT、序号和 MODSEQ 在并发 IMAP 命令下错乱。
    private static readonly AsyncKeyedLock<long> MailboxLocks = new();
    private const string SubscriptionPrefix = "imap.subscription.";
    private const string DefaultSubscriptionSeedPrefix = "imap.default-subscription-seeded.";
    private const string SuppressedDefaultFolderPrefix = "imap.default-folder-suppressed.";
    public MailboxService(
        IDbContextFactory<MailDbContext> dbFactory,
        IMessageContentStore contentStore,
        SystemSettingsService systemSettings)
        : this(
            dbFactory,
            contentStore,
            systemSettings,
            new SentCopyService(
                dbFactory,
                contentStore,
                Microsoft.Extensions.Options.Options.Create(new MailRulesOptions()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SentCopyService>.Instance),
            Microsoft.Extensions.Options.Options.Create(new MaintenanceOptions()),
            null)
    {
    }

    public async Task<IReadOnlyList<MailboxSummary>> ListAsync(long accountId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var mailboxes = await db.Mailboxes
            .Where(x => x.AccountId == accountId)
            .ToListAsync(cancellationToken);
        var result = new List<MailboxSummary>(mailboxes.Count);
        foreach (var mailbox in mailboxes)
        {
            result.Add(await SummarizeAsync(db, mailbox, cancellationToken));
        }

        return await OrderForAccountAsync(accountId, result, cancellationToken);
    }

    public async Task EnsureDefaultFoldersAsync(long accountId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domainId = await db.Accounts.AsNoTracking()
            .Where(x => x.Id == accountId)
            .Select(x => (long?)x.DomainId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("Account not found.");
        var settings = await systemSettings.GetDomainMailboxSettingsAsync(domainId, cancellationToken, useCache: true);
        var existingMailboxes = await db.Mailboxes.IgnoreQueryFilters()
            .Where(x => x.AccountId == accountId)
            .ToListAsync(cancellationToken);
        var seen = new HashSet<string>(
            existingMailboxes.Where(x => x.DeletedAt == null).Select(x => x.Name),
            StringComparer.OrdinalIgnoreCase);
        var defaultFolders = settings.DefaultFolders.Select(MailboxNames.Normalize).ToArray();
        var subscriptionKeys = await db.SystemSettings
            .Where(x => x.Key.StartsWith(SubscriptionAccountPrefix(accountId)))
            .Select(x => x.Key)
            .ToListAsync(cancellationToken);
        var seedKeys = await db.SystemSettings
            .Where(x => x.Key.StartsWith(DefaultSubscriptionSeedAccountPrefix(accountId)))
            .Select(x => x.Key)
            .ToListAsync(cancellationToken);
        var subscriptions = subscriptionKeys.ToHashSet(StringComparer.Ordinal);
        var seeded = seedKeys.ToHashSet(StringComparer.Ordinal);
        var suppressedKeys = await db.SystemSettings
            .Where(x => x.Key.StartsWith(SuppressedDefaultFolderAccountPrefix(accountId)))
            .Select(x => x.Key)
            .ToListAsync(cancellationToken);
        var suppressed = suppressedKeys.ToHashSet(StringComparer.Ordinal);
        foreach (var normalized in defaultFolders)
        {
            if (!MailboxNames.IsSystemFolder(normalized)
                && suppressed.Contains(SuppressedDefaultFolderKey(accountId, normalized)))
                continue;
            // 默认文件夹统一走 Normalize，避免大小写或分隔符差异造成重复文件夹。
            if (seen.Add(normalized))
            {
                var deleted = existingMailboxes.FirstOrDefault(x =>
                    x.DeletedAt != null && x.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase));
                if (deleted is null)
                {
                    db.Mailboxes.Add(new Mailbox { AccountId = accountId, Name = normalized });
                }
                else
                {
                    deleted.DeletedAt = null;
                    deleted.DeletedBy = null;
                    deleted.PurgeAfter = null;
                    var cleanupItems = await db.CleanupQueue
                        .Where(x => x.ResourceType == CleanupResourceType.Mailbox
                            && x.ResourceId == deleted.Id
                            && (x.Status == CleanupQueueStatus.Pending || x.Status == CleanupQueueStatus.Failed))
                        .ToListAsync(cancellationToken);
                    foreach (var item in cleanupItems)
                    {
                        item.Status = CleanupQueueStatus.Restored;
                        item.CompletedAt = DateTimeOffset.UtcNow;
                    }
                }
            }

            // 每个默认文件夹只自动订阅一次；用户后续主动取消订阅时不会在下次登录被恢复。
            var seedKey = DefaultSubscriptionSeedKey(accountId, normalized);
            if (!seeded.Add(seedKey)) continue;
            var subscriptionKey = SubscriptionKey(accountId, normalized);
            if (subscriptions.Add(subscriptionKey))
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    Key = subscriptionKey,
                    Value = JsonSerializer.Serialize(normalized)
                });
            }
            db.SystemSettings.Add(new SystemSetting { Key = seedKey, Value = "true" });
        }

        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<MailboxSummary?> SelectAsync(long accountId, string mailboxName, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var mailbox = await FindMailboxAsync(db, accountId, MailboxNames.Normalize(mailboxName), cancellationToken);
        return mailbox is null ? null : await SummarizeAsync(db, mailbox, cancellationToken);
    }

    public async Task<long> GetMailboxSizeAsync(long mailboxId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.MailboxMessages.Where(x => x.MailboxId == mailboxId)
            .SumAsync(x => x.Message.Size, cancellationToken);
    }

    public async Task<long> CountFlaggedMessagesAsync(long mailboxId, string flag, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var token = $" {flag.ToLowerInvariant()} ";
        return await db.MailboxMessages.LongCountAsync(x => x.MailboxId == mailboxId
            && (" " + x.Flags.ToLower() + " ").Contains(token), cancellationToken);
    }

    public async Task<MailboxSummary> CreateAsync(long accountId, string mailboxName, CancellationToken cancellationToken)
    {
        var normalized = MailboxNames.Normalize(mailboxName);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await FindMailboxAsync(db, accountId, normalized, cancellationToken);
        if (existing is not null)
        {
            if (existing.PendingDeletionJobId is not null)
                throw new InvalidOperationException("Mailbox deletion is in progress.");
            return await SummarizeAsync(db, existing, cancellationToken);
        }

        var mailbox = new Mailbox { AccountId = accountId, Name = normalized, UidValidity = NewUidValidity() };
        db.Mailboxes.Add(mailbox);
        await db.SaveChangesAsync(cancellationToken);
        return await SummarizeAsync(db, mailbox, cancellationToken);
    }

    public async Task DeleteAsync(long accountId, string mailboxName, CancellationToken cancellationToken)
    {
        var normalized = MailboxNames.Normalize(mailboxName);
        if (MailboxNames.IsSystemFolder(normalized))
        {
            throw new InvalidOperationException($"System mailbox '{normalized}' cannot be deleted.");
        }

        if (folderManagement is not null)
        {
            var job = await folderManagement.RequestAccountDeletionAsync(accountId, normalized, "imap", cancellationToken);
            throw new InvalidOperationException($"Mailbox deletion is scheduled (job {job.Id}); messages are being moved to INBOX.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var mailbox = await FindMailboxAsync(db, accountId, normalized, cancellationToken)
            ?? throw new KeyNotFoundException("Mailbox not found.");
        if (await HasChildMailboxAsync(db, accountId, mailbox.Name, cancellationToken))
        {
            throw new InvalidOperationException("Mailbox has child mailboxes.");
        }

        var now = DateTimeOffset.UtcNow;
        var purgeAfter = now.AddDays(Math.Clamp(maintenance?.Value.SoftDeleteRetentionDays ?? 30, 1, 3650));
        // IMAP 删除文件夹走软删除与清理队列，给管理端恢复和延迟清理留下窗口。
        mailbox.DeletedAt = now;
        mailbox.DeletedBy = "imap";
        mailbox.PurgeAfter = purgeAfter;
        db.CleanupQueue.Add(new CleanupQueueItem
        {
            ResourceType = CleanupResourceType.Mailbox,
            ResourceId = mailbox.Id,
            AccountId = accountId,
            CreatedAt = now,
            PurgeAfter = purgeAfter
        });
        db.SystemSettings.RemoveRange(await db.SystemSettings
            .Where(x => x.Key == SubscriptionKey(accountId, mailbox.Name))
            .ToListAsync(cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RenameAsync(
        long accountId,
        string existingMailboxName,
        string newMailboxName,
        CancellationToken cancellationToken)
    {
        var existingName = MailboxNames.Normalize(existingMailboxName);
        var targetName = MailboxNames.Normalize(newMailboxName);
        if (MailboxNames.IsSystemFolder(existingName))
        {
            throw new InvalidOperationException($"System mailbox '{existingName}' cannot be renamed.");
        }
        if (MailboxNames.IsSystemFolder(targetName))
        {
            throw new InvalidOperationException($"Cannot rename a mailbox to system mailbox '{targetName}'.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        if (await FindMailboxAsync(db, accountId, targetName, cancellationToken) is not null)
        {
            throw new InvalidOperationException("Destination mailbox already exists.");
        }

        var existing = await FindMailboxAsync(db, accountId, existingName, cancellationToken)
            ?? throw new KeyNotFoundException("Mailbox not found.");
        var oldName = existing.Name;
        var mailboxes = await db.Mailboxes
            .Where(x => x.AccountId == accountId)
            .ToListAsync(cancellationToken);
        var oldPrefix = oldName + "/";
        if (mailboxes.Any(x => x.PendingDeletionJobId is not null
            && (MailboxNames.Equals(x.Name, oldName)
                || x.Name.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)
                || targetName.StartsWith(x.Name + "/", StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidOperationException("A mailbox in the renamed tree is being deleted.");
        }
        // IMAP 允许重命名自定义父文件夹时联动其子文件夹。
        foreach (var mailbox in mailboxes)
        {
            if (mailbox.Id == existing.Id)
            {
                mailbox.Name = targetName;
            }
            else if (mailbox.Name.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                mailbox.Name = targetName + mailbox.Name[oldName.Length..];
            }
        }

        await RenameSubscriptionsAsync(db, accountId, existingName, targetName, renameChildren: true, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        foreach (var mailbox in mailboxes) mailboxChanges?.Pulse(mailbox.Id);
    }

    public async Task SubscribeAsync(long accountId, string mailboxName, CancellationToken cancellationToken)
    {
        var normalized = MailboxNames.Normalize(mailboxName);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (await FindMailboxAsync(db, accountId, normalized, cancellationToken) is null)
        {
            throw new KeyNotFoundException("Mailbox not found.");
        }

        var key = SubscriptionKey(accountId, normalized);
        var setting = await db.SystemSettings.SingleOrDefaultAsync(x => x.Key == key, cancellationToken);
        if (setting is null)
        {
            db.SystemSettings.Add(new SystemSetting { Key = key, Value = JsonSerializer.Serialize(normalized) });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task UnsubscribeAsync(long accountId, string mailboxName, CancellationToken cancellationToken)
    {
        var key = SubscriptionKey(accountId, MailboxNames.Normalize(mailboxName));
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var setting = await db.SystemSettings.SingleOrDefaultAsync(x => x.Key == key, cancellationToken);
        if (setting is null) return;
        db.SystemSettings.Remove(setting);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MailboxSummary>> ListSubscribedAsync(long accountId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var prefix = SubscriptionAccountPrefix(accountId);
        var names = await db.SystemSettings.AsNoTracking()
            .Where(x => x.Key.StartsWith(prefix))
            .Select(x => x.Value)
            .ToListAsync(cancellationToken);
        var result = new List<MailboxSummary>();
        foreach (var value in names)
        {
            var name = JsonSerializer.Deserialize<string>(value) ?? string.Empty;
            var mailbox = await FindMailboxAsync(db, accountId, name, cancellationToken);
            if (mailbox is not null)
            {
                result.Add(await SummarizeAsync(db, mailbox, cancellationToken));
            }
        }

        return await OrderForAccountAsync(accountId, result, cancellationToken);
    }

    public async Task<IReadOnlyList<MailboxItem>> FetchAsync(
        long mailboxId,
        string sequenceSet,
        bool useUid,
        CancellationToken cancellationToken)
    {
        await using var snapshot = await CreateFetchSnapshotAsync(mailboxId, sequenceSet, useUid, cancellationToken);
        var result = new List<MailboxItem>();
        await foreach (var item in snapshot.ReadAsync(cancellationToken)) result.Add(item);
        return result;
    }

    public async Task<IMailboxSelectionSnapshot> CreateFetchSnapshotAsync(
        long mailboxId, string sequenceSet, bool useUid, CancellationToken cancellationToken)
    {
        using var performance = PerformanceTelemetry.Stage("mailbox.snapshot");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var pending = new List<(string Key, Anchor Value)>();
        var snapshot = await CreateSelectionAsync(db, mailboxId, sequenceSet, useUid, cancellationToken, disk, pending);
        try
        {
            await transaction.CommitAsync(cancellationToken);
            foreach (var item in pending) disk?.Put(item.Key, item.Value);
            return snapshot;
        }
        catch { await snapshot.DisposeAsync(); throw; }
    }

    private sealed record Anchor(long Value);
    private static async Task<IMailboxSelectionSnapshot> CreateSelectionAsync(
        MailDbContext db, long mailboxId, string sequenceSet, bool useUid, CancellationToken cancellationToken,
        MailDiskCache? cache = null, List<(string Key, Anchor Value)>? pending = null)
    {
        var baseQuery = db.MailboxMessages.AsNoTracking().Where(x => x.MailboxId == mailboxId);
        // Only read-only snapshots may use hints. STORE/MOVE/EXPUNGE always resolve against live rows.
        var version = cache == null || !db.Database.IsRelational() ? null :
            await db.Mailboxes.Where(m => m.Id == mailboxId)
                .Select(m => new { m.UidValidity, m.UidNext, m.HighestModSeq, m.MessageCount,
                    Maximum = db.MailboxMessages.Where(x => x.MailboxId == m.Id).Max(x => (long?)x.Uid) ?? 0 })
                .SingleOrDefaultAsync(cancellationToken);
        var maximumUid = version?.Maximum ?? await baseQuery.MaxAsync(x => (long?)x.Uid, cancellationToken) ?? 0;
        var prefix = version == null || maximumUid < 256 ? null :
            $"rank1:{db.Database.GetDbConnection().DataSource}:{db.Database.GetDbConnection().Database}:{mailboxId}:{version.UidValidity}:{version.UidNext}:{version.HighestModSeq}:{version.MessageCount}:{maximumUid}";
        var maximum = useUid ? maximumUid : version?.MessageCount ?? await baseQuery.LongCountAsync(cancellationToken);
        var ranges = SequenceSet.MergeRanges(SequenceSet.ParseRanges(sequenceSet, maximum));
        var snapshot = new MailboxSelectionSnapshot();
        try
        {
            if (useUid)
            {
                var ranks = prefix == null ? null : cache!.Read<Anchor>(ranges.Take(128).Select(r => $"{prefix}:u:{r.Start}"));
                var populate = 8;
                foreach (var (start, end) in ranges)
                {
                    var key = $"{prefix}:u:{start}";
                    long sequence;
                    if (start <= 1) sequence = 0;
                    else if (ranks?.GetValueOrDefault(key) is { } rank && rank.Value >= 0 && rank.Value <= version!.MessageCount)
                        sequence = rank.Value;
                    else
                    {
                        sequence = await baseQuery.LongCountAsync(x => x.Uid < start, cancellationToken);
                        if (prefix != null && populate-- > 0) pending?.Add((key, new Anchor(sequence)));
                    }
                    var lastUid = start == long.MinValue ? long.MinValue : start - 1;
                    while (true)
                    {
                        var page = await baseQuery.Where(x => x.Uid >= start && x.Uid > lastUid && x.Uid <= end)
                            .OrderBy(x => x.Uid).Take(256)
                            .Select(x => new MailboxItem(x.Id, 0, x.Uid, x.Flags, x.ModSeq,
                                x.InternalDate, x.Message.Size, x.Message.ContentKey, x.MessageId))
                            .ToListAsync(cancellationToken);
                        foreach (var item in page)
                            await snapshot.AddAsync(item with { Sequence = ++sequence }, cancellationToken);
                        if (page.Count < 256) break;
                        lastUid = page[^1].Uid;
                    }
                }
            }
            else if (ranges.Count == 1 && ranges[0].Start > 0 && ranges[0].Start <= maximum
                && maximum - ranges[0].Start < 256)
            {
                var (start, end) = ranges[0];
                var last = Math.Min(maximum, end);
                var page = await baseQuery.OrderByDescending(x => x.Uid)
                    .Skip((int)(maximum - last)).Take((int)(last - start + 1))
                    .Select(x => new MailboxItem(x.Id, 0, x.Uid, x.Flags, x.ModSeq,
                        x.InternalDate, x.Message.Size, x.Message.ContentKey, x.MessageId))
                    .ToListAsync(cancellationToken);
                for (var i = page.Count - 1; i >= 0; i--)
                    await snapshot.AddAsync(page[i] with { Sequence = last - i }, cancellationToken);
            }
            else if (ranges.Count > 0)
            {
                var lastUid = long.MinValue;
                var maximumSequence = ranges[^1].End;
                long sequence = 0;
                var skip = (Math.Min(maximum, ranges[0].Start) - 1) / 256 * 256;
                if (prefix != null && skip is >= 256 and <= int.MaxValue)
                {
                    var key = $"{prefix}:s:{skip}";
                    var anchor = cache!.Read<Anchor>([key]).GetValueOrDefault(key);
                    if (anchor is null || anchor.Value <= 0 || anchor.Value >= maximumUid)
                    {
                        anchor = new Anchor(await baseQuery.OrderBy(x => x.Uid).Skip((int)skip - 1)
                            .Select(x => x.Uid).FirstOrDefaultAsync(cancellationToken));
                        if (anchor.Value > 0) pending?.Add((key, anchor));
                    }
                    if (anchor.Value > 0) { lastUid = anchor.Value; sequence = skip; }
                }
                while (sequence < maximumSequence)
                {
                    var page = await baseQuery.Where(x => x.Uid > lastUid && x.Uid <= maximumUid)
                        .OrderBy(x => x.Uid).Take((int)Math.Min(256, maximumSequence - sequence))
                        .Select(x => new { x.Id, x.Uid })
                        .ToListAsync(cancellationToken);
                    if (page.Count == 0) break;
                    var selected = new List<(long Id, long Sequence)>();
                    foreach (var item in page)
                    {
                        sequence++;
                        if (SequenceSet.Contains(ranges, sequence)) selected.Add((item.Id, sequence));
                    }
                    if (selected.Count > 0)
                    {
                        var ids = selected.Select(x => x.Id).ToArray();
                        var details = await baseQuery.WhereIdIn(x => x.Id, ids)
                            .Select(x => new MailboxItem(x.Id, 0, x.Uid, x.Flags, x.ModSeq,
                                x.InternalDate, x.Message.Size, x.Message.ContentKey, x.MessageId))
                            .ToDictionaryAsync(x => x.Id, cancellationToken);
                        foreach (var (id, number) in selected)
                            await snapshot.AddAsync(details[id] with { Sequence = number }, cancellationToken);
                    }
                    lastUid = page[^1].Uid;
                    if (page.Count < 256) break;
                }
            }
            await snapshot.SealAsync(cancellationToken);
            return snapshot;
        }
        catch
        {
            await snapshot.DisposeAsync();
            throw;
        }
    }

    public async Task<IReadOnlyList<long>> SearchAsync(
        long mailboxId,
        string criteria,
        bool useUid,
        CancellationToken cancellationToken)
    {
        var normalized = criteria.Trim().ToUpperInvariant();
        var uidCriterion = normalized.StartsWith("UID ", StringComparison.Ordinal);
        if (uidCriterion || (normalized.Length > 0 && (char.IsAsciiDigit(normalized[0]) || normalized[0] == '*')))
        {
            var set = uidCriterion ? normalized[4..].TrimStart() : normalized;
            if (!IsSearchNumberSet(set)) throw new FormatException("Invalid SEARCH number set.");
            await using var selection = await CreateFetchSnapshotAsync(mailboxId, set, uidCriterion, cancellationToken);
            var numbers = new List<long>();
            await foreach (var item in selection.ReadAsync(cancellationToken))
                numbers.Add(useUid ? item.Uid : item.Sequence);
            return numbers;
        }
        if (TryParseFlagSearch(normalized, out var flag, out var hasFlag))
        {
            await using var searchDb = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (searchDb.Database.IsRelational())
                return await SearchFlagsAsync(searchDb, mailboxId, flag, hasFlag, useUid, cancellationToken);
        }
        var dateSearch = TryParseDateSearch(criteria, out var operatorName, out var date);
        if (dateSearch && date.Year is >= 3 and <= 9997)
        {
            await using var searchDb = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (searchDb.Database.IsSqlite())
                return await SearchSqliteDatesAsync(searchDb, mailboxId, operatorName, date,
                    useUid, cancellationToken);
        }
        var charset = "UTF-8";
        var headerName = string.Empty;
        var headerNeedle = string.Empty;
        var bodyNeedle = string.Empty;
        var headerSearch = !dateSearch && TryParseHeaderSearch(criteria, out charset, out headerName, out headerNeedle);
        var includeHeaders = false;
        var textSearch = !dateSearch && !headerSearch && TryParseTextSearch(criteria, out charset, out bodyNeedle, out includeHeaders);
        if ((headerSearch || textSearch) && !IsSupportedSearchCharset(charset))
            throw new InvalidOperationException($"Unsupported search charset: {charset}.");
        var tokens = criteria.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 2 && tokens[0].ToUpperInvariant() is "LARGER" or "SMALLER"
            && long.TryParse(tokens[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
        {
            var larger = tokens[0].Equals("LARGER", StringComparison.OrdinalIgnoreCase);
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var messages = db.MailboxMessages.AsNoTracking().Where(x => x.MailboxId == mailboxId);
            if (useUid)
                return await messages.Where(x => larger ? x.Message.Size > size : x.Message.Size < size)
                    .OrderBy(x => x.Uid).Select(x => x.Uid).ToListAsync(cancellationToken);
            var sizes = messages.OrderBy(x => x.Uid).Select(x => x.Message.Size).AsAsyncEnumerable();
            var sequences = new List<long>();
            long sequence = 0;
            await foreach (var bytes in sizes.WithCancellation(cancellationToken))
            {
                sequence++;
                if (larger ? bytes > size : bytes < size) sequences.Add(sequence);
            }
            return sequences;
        }
        if (!dateSearch && !headerSearch && !textSearch && flag.Length == 0 && normalized != "ALL")
            throw new FormatException("Invalid or unsupported SEARCH criteria.");
        await using var snapshot = await CreateFetchSnapshotAsync(mailboxId, "1:*", false, cancellationToken);
        var normalizedNeedle = headerSearch ? NormalizeSearchText(headerNeedle)
            : textSearch ? NormalizeSearchText(bodyNeedle) : string.Empty;
        var matches = new List<long>();
        using var fullText = textSearch && searchOptions?.Value.Enabled == true ? disk?.TextIndex.Find(normalizedNeedle) : null;
        var batchSize = textSearch ? 16 : 32;
        var batch = new List<MailboxItem>(batchSize);
        await foreach (var item in snapshot.ReadAsync(cancellationToken))
        {
            batch.Add(item);
            if (batch.Count == batchSize) await ProcessBatchAsync();
        }
        if (batch.Count > 0) await ProcessBatchAsync();
        return matches;

        async Task ProcessBatchAsync()
        {
            var bodyHits = fullText?.Resolve(batch);
            Dictionary<long, MessageSearchRecord> indexed = [];
            if ((headerSearch || textSearch) && searchOptions?.Value.Enabled == true)
            {
                var storedIds = batch.Select(x => x.MessageId).Distinct()
                    .Where(id => bodyHits == null || !bodyHits.TryGetValue(id, out var hit) || (!hit && includeHeaders)).ToArray();
                if (storedIds.Length > 0)
                {
                    await using var searchDb = await dbFactory.CreateDbContextAsync(cancellationToken);
                    var query = searchDb.MessageSearchRecords.AsNoTracking().WhereIdIn(x => x.MessageId, storedIds);
                    var headersOnly = headerSearch || (includeHeaders && bodyHits != null && storedIds.All(bodyHits.ContainsKey));
                    indexed = headersOnly
                        ? await query.Select(x => new MessageSearchRecord { MessageId = x.MessageId,
                            ParserVersion = x.ParserVersion, Status = x.Status, Complete = x.Complete,
                            Subject = x.Subject, HeadersJson = x.HeadersJson }).ToDictionaryAsync(x => x.MessageId, cancellationToken)
                        : await query.Select(x => new MessageSearchRecord { MessageId = x.MessageId,
                            ParserVersion = x.ParserVersion, Status = x.Status, Complete = x.Complete,
                            Body = x.Body, HeadersJson = includeHeaders ? x.HeadersJson : "{}" }).ToDictionaryAsync(x => x.MessageId, cancellationToken);
                }
            }
            foreach (var item in batch)
            {
                var selected = true;
                if (dateSearch)
                {
                    var itemDate = item.InternalDate.LocalDateTime.Date;
                    selected = operatorName switch
                    {
                        "SINCE" => itemDate >= date,
                        "BEFORE" => itemDate < date,
                        "ON" => itemDate == date,
                        _ => true
                    };
                }
                else if (headerSearch || textSearch)
                {
                    var indexMatch = bodyHits != null && bodyHits.TryGetValue(item.MessageId, out var hit) && (hit || !includeHeaders)
                        ? hit : indexed.TryGetValue(item.MessageId, out var record)
                        ? MatchIndexed(record, headerSearch, headerName, normalizedNeedle,
                            searchOptions?.Value.UseCompleteHeaders ?? true, includeHeaders) : null;
                    if (indexMatch is not null) selected = indexMatch.Value;
                    else
                    {
                        using var heavyPermit = resources is not null ? await resources.LargeMime.AcquireAsync(cancellationToken) : null;
                        await using var content = await contentStore.OpenReadAsync(item.ContentKey, cancellationToken);
                        using var message = await MimeMessage.LoadAsync(content,
                            content.CanSeek && (searchOptions?.Value.UsePersistentSearchStreams ?? false), cancellationToken);
                        if (headerSearch)
                        {
                            var values = headerName.Equals("SUBJECT", StringComparison.OrdinalIgnoreCase)
                                ? [message.Subject ?? string.Empty]
                                : message.Headers.Where(x => x.Field.Equals(headerName, StringComparison.OrdinalIgnoreCase))
                                    .Select(x => x.Value).ToArray();
                            selected = values.Any(value => NormalizeSearchText(UnfoldHeaderValue(value))
                                .Contains(normalizedNeedle, StringComparison.Ordinal));
                        }
                        else selected = (includeHeaders && message.Headers.Any(h =>
                            MatchesSearchHeaderLine(h.Field, NormalizeSearchText(UnfoldHeaderValue(h.Value)), normalizedNeedle)))
                            || (TryMatchAsciiBody(message, normalizedNeedle, cancellationToken)
                            ?? NormalizeSearchText(ExtractSearchableBody(message,
                                searchOptions?.Value.CacheDecodedSearchBodies ?? true),
                                searchOptions?.Value.UseAsciiSearchNormalization ?? true)
                                .Contains(normalizedNeedle, StringComparison.Ordinal));
                    }
                }
                else if (flag.Length > 0)
                    selected = HasFlag(item.Flags, flag) == hasFlag;
                if (selected) matches.Add(useUid ? item.Uid : item.Sequence);
            }
            batch.Clear();
        }
    }

    private static bool? MatchIndexed(MessageSearchRecord record, bool headerSearch, string headerName, string needle,
        bool useCompleteHeaders, bool includeHeaders)
    {
        if (record.ParserVersion != MessageSearchBackfillService.ParserVersion
            || record.Status is not ("Ready" or "Incomplete" or "HeadersReady")) return null;
        bool found;
        if (!headerSearch && record.Body.Contains(needle, StringComparison.Ordinal)) return true;
        if (!headerSearch && !includeHeaders) return record.Complete ? false : null;
        if (headerSearch && headerName.Equals("SUBJECT", StringComparison.OrdinalIgnoreCase))
            found = record.Subject.Contains(needle, StringComparison.Ordinal);
        else
        {
            Dictionary<string, string[]>? headers;
            try { headers = JsonSerializer.Deserialize<Dictionary<string, string[]>>(record.HeadersJson); }
            catch (JsonException) { return null; }
            found = headers is not null && headers.Any(pair =>
                includeHeaders ? pair.Value.Any(value => MatchesSearchHeaderLine(pair.Key, value, needle))
                : pair.Key.Equals(headerName, StringComparison.OrdinalIgnoreCase)
                    && pair.Value.Any(value => value.Contains(needle, StringComparison.Ordinal)));
        }
        return found || record.Complete || (headerSearch && useCompleteHeaders && record.Status == "HeadersReady")
            ? found : null;
    }

    private static async Task<IReadOnlyList<long>> SearchFlagsAsync(MailDbContext db, long mailboxId, string flag, bool hasFlag,
        bool useUid, CancellationToken cancellationToken)
    {
        var sqlite = db.Database.IsSqlite();
        var position = sqlite
            ? "instr(lower(' ' || ranked.Flags || ' '), @flag)"
            : "locate(@flag, lower(concat(' ', ranked.Flags, ' ')))";
        // Number every message before filtering: IMAP sequence numbers must not be renumbered by SEARCH.
        var sql = $"""
            SELECT ranked.Uid, ranked.SequenceNumber
            FROM (
                SELECT Uid, Flags, ROW_NUMBER() OVER (ORDER BY Uid) AS SequenceNumber
                FROM mailbox_messages WHERE MailboxId = @mailbox AND DeletedAt IS NULL
            ) AS ranked
            WHERE {position} {(hasFlag ? ">" : "=")} 0
            ORDER BY ranked.Uid
            """;
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        AddParameter(command, "@mailbox", mailboxId);
        AddParameter(command, "@flag", $" {flag.ToLowerInvariant()} ");
        var matches = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            matches.Add(reader.GetInt64(useUid ? 0 : 1));
        return matches;
    }

    private static async Task<IReadOnlyList<long>> SearchSqliteDatesAsync(MailDbContext db, long mailboxId,
        string dateOperator, DateTime date, bool useUid, CancellationToken cancellationToken)
    {
        // SQLite stores DateTimeOffset as UTC ticks. A two-day SQL window is deliberately wider than
        // any local UTC offset; the original LocalDateTime.Date comparison remains the final authority.
        var lower = dateOperator == "BEFORE" ? DateTime.MinValue.Ticks : date.AddDays(-2).Ticks;
        var upper = dateOperator == "SINCE" ? long.MaxValue : date.AddDays(2).Ticks;
        const string sql = """
            SELECT ranked.Uid, ranked.SequenceNumber, ranked.InternalDate
            FROM (
                SELECT Uid, InternalDate, ROW_NUMBER() OVER (ORDER BY Uid) AS SequenceNumber
                FROM mailbox_messages WHERE MailboxId = @mailbox AND DeletedAt IS NULL
            ) AS ranked
            WHERE ranked.InternalDate >= @lower AND ranked.InternalDate < @upper
            ORDER BY ranked.Uid
            """;
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        AddParameter(command, "@mailbox", mailboxId);
        AddParameter(command, "@lower", lower);
        AddParameter(command, "@upper", upper);
        var matches = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var itemDate = new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero).LocalDateTime.Date;
            if (dateOperator switch
                {
                    "SINCE" => itemDate >= date,
                    "BEFORE" => itemDate < date,
                    _ => itemDate == date
                })
                matches.Add(reader.GetInt64(useUid ? 0 : 1));
        }
        return matches;
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static bool TryParseFlagSearch(string normalized, out string flag, out bool hasFlag)
    {
        (flag, hasFlag) = normalized switch
        {
            "SEEN" => ("\\Seen", true), "UNSEEN" => ("\\Seen", false),
            "DELETED" => ("\\Deleted", true), "UNDELETED" => ("\\Deleted", false),
            "FLAGGED" => ("\\Flagged", true), "UNFLAGGED" => ("\\Flagged", false),
            "DRAFT" => ("\\Draft", true), "UNDRAFT" => ("\\Draft", false),
            "ANSWERED" => ("\\Answered", true), "UNANSWERED" => ("\\Answered", false),
            _ => (string.Empty, false)
        };
        if (flag.Length != 0) return true;
        var split = normalized.IndexOf(' ');
        if (split < 0 || normalized[..split] is not ("KEYWORD" or "UNKEYWORD")) return false;
        var keyword = normalized[(split + 1)..].TrimStart();
        if (keyword.Length == 0 || keyword.Any(c => c <= ' ' || c >= '\u007f' || "(){%*\"\\]".Contains(c)))
            throw new FormatException("Expected a keyword atom.");
        flag = keyword;
        hasFlag = normalized[..split] == "KEYWORD";
        return true;
    }

    public async Task StoreFlagsAsync(
        long mailboxId,
        string sequenceSet,
        bool useUid,
        string operation,
        IReadOnlyCollection<string> flags,
        CancellationToken cancellationToken)
    {
        var mailboxLock = await MailboxLocks.AcquireAsync(mailboxId, cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await MailboxWriteCoordinator.BeginForMailboxAsync(db, mailboxId, cancellationToken);
            await using var selection = await CreateSelectionAsync(db, mailboxId, sequenceSet, useUid, cancellationToken);
            var mailbox = await db.Mailboxes.SingleAsync(x => x.Id == mailboxId, cancellationToken);
            var batch = new List<long>(256);
            async Task ApplyBatchAsync()
            {
                var messages = await db.MailboxMessages
                    .Where(x => x.MailboxId == mailboxId)
                    .WhereIdIn(x => x.Id, batch)
                    .OrderBy(x => x.Uid).ToListAsync(cancellationToken);
                foreach (var message in messages)
                {
                    var current = ParseFlags(message.Flags);
                    var wasFlagged = current.Contains(@"\Flagged");
                    if (operation.StartsWith('+')) current.UnionWith(flags);
                    else if (operation.StartsWith('-')) current.ExceptWith(flags);
                    else current = new HashSet<string>(flags, StringComparer.OrdinalIgnoreCase);
                    if (!current.Contains(@"\Flagged") && (wasFlagged ||
                        operation.StartsWith('-') && flags.Contains(@"\Flagged", StringComparer.OrdinalIgnoreCase)))
                        MailFlagColors.ClearBits(current);
                    message.Flags = string.Join(' ', current.Order(StringComparer.OrdinalIgnoreCase));
                    message.ModSeq = ++mailbox.HighestModSeq;
                }
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear();
                mailbox = await db.Mailboxes.SingleAsync(x => x.Id == mailboxId, cancellationToken);
                batch.Clear();
            }
            await foreach (var item in selection.ReadAsync(cancellationToken))
            {
                batch.Add(item.Id);
                if (batch.Count == 256) await ApplyBatchAsync();
            }
            if (batch.Count > 0) await ApplyBatchAsync();
            await transaction.CommitAsync(cancellationToken);
            mailboxChanges?.Pulse(mailboxId);
        }
        finally
        {
            mailboxLock.Dispose();
        }
    }

    public Task SetFlagColorAsync(long mailboxId, IReadOnlyCollection<long> mailboxMessageIds, string color,
        CancellationToken cancellationToken)
    {
        if (!MailFlagColors.IsValid(color)) throw new ArgumentOutOfRangeException(nameof(color));
        return StoreFlagsForIdsAsync(mailboxId, mailboxMessageIds, flags => MailFlagColors.SetForWebmail(flags, color), cancellationToken);
    }

    public async Task MarkSeenAsync(
        long mailboxId,
        IReadOnlyCollection<long> mailboxMessageIds,
        CancellationToken cancellationToken)
    {
        if (mailboxMessageIds.Count == 0)
        {
            return;
        }

        await StoreFlagsForIdsAsync(mailboxId, mailboxMessageIds, flags => flags.Add(@"\Seen"), cancellationToken);
    }

    public Task<IReadOnlyList<ExpungedMailboxItem>> ExpungeAsync(long mailboxId, CancellationToken cancellationToken) =>
        ExpungeAsync(mailboxId, null, cancellationToken);

    public Task<IReadOnlyList<ExpungedMailboxItem>> ExpungeUidAsync(long mailboxId, long uid, CancellationToken cancellationToken) =>
        ExpungeUidSetAsync(mailboxId, uid.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken);

    public Task<IReadOnlyList<ExpungedMailboxItem>> ExpungeUidSetAsync(long mailboxId, string uidSet, CancellationToken cancellationToken) =>
        ExpungeAsync(mailboxId, uidSet, cancellationToken);

    public async Task PurgeWebmailAsync(long mailboxId, string uidSet, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(uidSet)) throw new ArgumentException("Missing UID set.");
        await ExpungeAsync(mailboxId, uidSet, cancellationToken, permanent: true);
    }

    private async Task<IReadOnlyList<ExpungedMailboxItem>> ExpungeAsync(long mailboxId, string? uidSet, CancellationToken cancellationToken, bool permanent = false)
    {
        var mailboxLock = await MailboxLocks.AcquireAsync(mailboxId, cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await MailboxWriteCoordinator.BeginForMailboxAsync(db, mailboxId, cancellationToken);
            await using var selection = await CreateSelectionAsync(db, mailboxId,
                uidSet ?? "1:*", uidSet is not null, cancellationToken);
            if (permanent && !await db.Mailboxes.AnyAsync(x => x.Id == mailboxId &&
                    (x.Name == "Trash" || x.Name == "Junk" || x.Name == "Drafts"), cancellationToken))
                throw new InvalidOperationException("Cannot permanently delete in this folder.");
            var expunged = new List<ExpungedMailboxItem>();
            var now = DateTimeOffset.UtcNow;
            var purgeAfter = permanent ? now : now.AddDays(Math.Clamp(maintenance?.Value.SoftDeleteRetentionDays ?? 30, 1, 3650));
            var batch = new List<long>(256);
            async Task ApplyBatchAsync()
            {
                var deletedMessages = await db.MailboxMessages
                    .Where(x => x.MailboxId == mailboxId)
                    .WhereIdIn(x => x.Id, batch)
                    .Include(x => x.Message)
                    .Include(x => x.Mailbox).ThenInclude(x => x.Account).ThenInclude(x => x.Domain)
                    .ToListAsync(cancellationToken);
                var queued = await db.CleanupQueue
                    .Where(x => x.ResourceType == CleanupResourceType.MailboxMessage
                        && x.ResourceId.HasValue
                        && (x.Status == CleanupQueueStatus.Pending || x.Status == CleanupQueueStatus.Failed))
                    .WhereIdIn(x => x.ResourceId!.Value, batch)
                    .ToListAsync(cancellationToken);
                var queuedByMessageId = queued.Where(x => x.ResourceId.HasValue)
                    .GroupBy(x => x.ResourceId!.Value)
                    .ToDictionary(x => x.Key, x => x.First().Id);
                foreach (var item in queued) item.PurgeAfter = purgeAfter;
                long releasedBytes = 0;
                foreach (var message in deletedMessages)
                {
                    message.DeletedAt = now;
                    message.DeletedBy = permanent ? "webmail-purge" : "imap";
                    message.PurgeAfter = purgeAfter;
                    if (!queuedByMessageId.TryGetValue(message.Id, out var queueId))
                    {
                        var cleanupItem = new CleanupQueueItem
                        {
                            ResourceType = CleanupResourceType.MailboxMessage,
                            ResourceId = message.Id,
                            ContentKey = message.Message.ContentKey,
                            AccountId = message.Mailbox.AccountId,
                            EstimatedBytes = message.Message.Size,
                            CreatedAt = now,
                            PurgeAfter = purgeAfter
                        };
                        db.CleanupQueue.Add(cleanupItem);
                        queueId = cleanupItem.Id;
                    }
                    if (!message.QuotaReleased)
                    {
                        message.QuotaReleased = true;
                        releasedBytes += message.Message.Size;
                        db.QuotaLedger.Add(new QuotaLedgerEntry
                        {
                            IdempotencyKey = $"mailbox-message:recycle:{queueId}",
                            AccountId = message.Mailbox.AccountId,
                            DomainId = message.Mailbox.Account.DomainId,
                            MailboxMessageId = message.Id,
                            Operation = QuotaLedgerOperation.Remove,
                            Bytes = -message.Message.Size
                        });
                    }
                }
                if (releasedBytes > 0)
                {
                    var account = deletedMessages[0].Mailbox.Account;
                    MailboxWriteAccounting.ApplyQuotaDelta(account, -releasedBytes);
                }
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear();
                batch.Clear();
            }
            await foreach (var item in selection.ReadAsync(cancellationToken))
            {
                if (!permanent && !HasFlag(item.Flags, "\\Deleted")) continue;
                expunged.Add(new ExpungedMailboxItem(item.Sequence, item.Uid));
                batch.Add(item.Id);
                if (batch.Count == 256) await ApplyBatchAsync();
            }
            if (batch.Count > 0) await ApplyBatchAsync();
            await transaction.CommitAsync(cancellationToken);
            if (expunged.Count > 0) mailboxChanges?.Pulse(mailboxId);
            return expunged;
        }
        finally
        {
            mailboxLock.Dispose();
        }
    }

    public async Task<CopyMoveResult> CopyAsync(
        long mailboxId,
        string sequenceSet,
        bool useUid,
        string destination,
        bool move,
        CancellationToken cancellationToken)
    {
        var mailboxLock = await MailboxLocks.AcquireAsync(mailboxId, cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var sourceAccountId = await db.Mailboxes.Where(x => x.Id == mailboxId).Select(x => x.AccountId).SingleAsync(cancellationToken);
            var destinationName = MailboxNames.Normalize(destination);
            var destinationId = await db.Mailboxes.Where(x => x.AccountId == sourceAccountId && x.Name == destinationName)
                .Select(x => x.Id).SingleAsync(cancellationToken);
            await using var transaction = await MailboxWriteCoordinator.BeginForMailboxesAsync(db, [mailboxId, destinationId], cancellationToken);
            var source = await db.Mailboxes.Include(x => x.Account).ThenInclude(x => x.Domain)
                .SingleAsync(x => x.Id == mailboxId, cancellationToken);
            var target = await FindMailboxAsync(db, source.AccountId, MailboxNames.Normalize(destination), cancellationToken)
                ?? throw new KeyNotFoundException("Destination mailbox does not exist.");
            if (target.PendingDeletionJobId is not null)
                throw new InvalidOperationException("Destination mailbox deletion is in progress.");
            await using var selection = await CreateSelectionAsync(db, mailboxId, sequenceSet, useUid, cancellationToken);
            var expunged = new List<ExpungedMailboxItem>();
            var sourceUids = new List<long>();
            var targetUids = new List<long>();
            await EnsureUidNextAtLeastAsync(db, target, cancellationToken);
            var movingToTrash = move && target.Name.Equals("Trash", StringComparison.OrdinalIgnoreCase);
            var movingFromTrash = move && source.Name.Equals("Trash", StringComparison.OrdinalIgnoreCase);
            var now = DateTimeOffset.UtcNow;
            var scheduledDeleteAt = now.AddDays(Math.Clamp(maintenance?.Value.SoftDeleteRetentionDays ?? 30, 1, 3650));
            long copyBytes = 0;
            await foreach (var item in selection.ReadAsync(cancellationToken)) copyBytes = checked(copyBytes + item.Size);
            if (!move)
            {
                var quota = MailboxWriteAccounting.CheckQuota(source.Account, copyBytes);
                if (quota == QuotaAvailability.AccountExceeded)
                    throw new InvalidOperationException("Mailbox quota exceeded.");
                if (quota == QuotaAvailability.DomainExceeded)
                    throw new InvalidOperationException("Domain quota exceeded.");
            }
            var batch = new List<MailboxItem>(256);
            async Task ApplyBatchAsync()
            {
                var ids = batch.Select(x => x.Id).ToArray();
                var messages = await db.MailboxMessages.Where(x => x.MailboxId == mailboxId)
                    .WhereIdIn(x => x.Id, ids).Include(x => x.Message).ToDictionaryAsync(x => x.Id, cancellationToken);
                foreach (var selectedItem in batch)
                {
                    if (!messages.TryGetValue(selectedItem.Id, out var message))
                        throw new InvalidOperationException("Mailbox selection changed during COPY/MOVE.");
                    if (move) expunged.Add(new ExpungedMailboxItem(selectedItem.Sequence, selectedItem.Uid));
                var targetUid = MailboxWriteAccounting.TakeUid(target);
                sourceUids.Add(message.Uid);
                targetUids.Add(targetUid);
                var targetMessage = new MailboxMessage
                {
                    MailboxId = target.Id,
                    MessageId = message.MessageId,
                    Uid = targetUid,
                    ModSeq = ++target.HighestModSeq,
                    Flags = message.Flags,
                    InternalDate = message.InternalDate,
                    ScheduledDeleteAt = movingToTrash ? scheduledDeleteAt : null
                };
                db.MailboxMessages.Add(targetMessage);
                if (!move)
                {
                    db.QuotaLedger.Add(new QuotaLedgerEntry
                    {
                        IdempotencyKey = $"mailbox-message:add:{targetMessage.Id}",
                        AccountId = source.AccountId,
                        DomainId = source.Account.DomainId,
                        MailboxMessageId = targetMessage.Id,
                        Operation = QuotaLedgerOperation.Add,
                        Bytes = message.Message.Size
                    });
                }
                if (movingToTrash)
                {
                    db.CleanupQueue.Add(new CleanupQueueItem
                    {
                        ResourceType = CleanupResourceType.MailboxMessage,
                        ResourceId = targetMessage.Id,
                        ContentKey = message.Message.ContentKey,
                        AccountId = source.AccountId,
                        EstimatedBytes = message.Message.Size,
                        CreatedAt = now,
                        PurgeAfter = scheduledDeleteAt
                    });
                }
                if (move)
                {
                    if (movingFromTrash)
                    {
                        var pending = await db.CleanupQueue
                            .Where(x => x.ResourceType == CleanupResourceType.MailboxMessage
                                && x.ResourceId == message.Id
                                && (x.Status == CleanupQueueStatus.Pending || x.Status == CleanupQueueStatus.Failed))
                            .ToListAsync(cancellationToken);
                        foreach (var item in pending)
                        {
                            item.Status = CleanupQueueStatus.Restored;
                            item.CompletedAt = now;
                        }
                    }
                    db.MailboxMessages.Remove(message);
                }
                }
                await db.SaveChangesAsync(cancellationToken);
                foreach (var entry in db.ChangeTracker.Entries().ToArray())
                    if (entry.Entity is MailboxMessage or StoredMessage or QuotaLedgerEntry or CleanupQueueItem)
                        entry.State = EntityState.Detached;
                batch.Clear();
            }
            await foreach (var item in selection.ReadAsync(cancellationToken))
            {
                batch.Add(item);
                if (batch.Count == 256) await ApplyBatchAsync();
            }
            if (batch.Count > 0) await ApplyBatchAsync();
            if (!move)
            {
                MailboxWriteAccounting.ApplyQuotaDelta(source.Account, copyBytes);
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            mailboxChanges?.Pulse(target.Id);
            if (move) mailboxChanges?.Pulse(source.Id);
            return new CopyMoveResult(source.UidValidity, target.UidValidity, sourceUids, targetUids, expunged.ToArray());
        }
        finally
        {
            mailboxLock.Dispose();
        }
    }

    public async Task<AppendResult> AppendAsync(
        long accountId,
        string mailboxName,
        Stream content,
        IReadOnlyCollection<string> flags,
        DateTimeOffset? internalDate,
        CancellationToken cancellationToken)
        => await sentCopies.AppendAsync(
            accountId,
            mailboxName,
            content,
            flags,
            internalDate,
            cancellationToken);

    public async Task<Stream> OpenMessageAsync(long mailboxMessageId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var key = await db.MailboxMessages
            .Where(x => x.Id == mailboxMessageId)
            .Select(x => x.Message.ContentKey)
            .SingleAsync(cancellationToken);
        return await contentStore.OpenReadAsync(key, cancellationToken);
    }

    // Callers must obtain the content key from an authorized mailbox selection.
    public Task<Stream> OpenMessageContentAsync(string contentKey, CancellationToken cancellationToken) =>
        contentStore.OpenReadAsync(contentKey, cancellationToken);

    private static async Task<MailboxSummary> SummarizeAsync(
        MailDbContext db,
        Mailbox mailbox,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.CompletedTask;
        return new MailboxSummary(mailbox.Id, mailbox.Name, mailbox.MessageCount, mailbox.UnseenCount,
            mailbox.UidValidity, mailbox.UidNext, mailbox.HighestModSeq);
    }

    private static Task<Mailbox?> FindMailboxAsync(
        MailDbContext db, long accountId, string normalizedName, CancellationToken cancellationToken) =>
        db.Database.IsRelational()
            ? db.Mailboxes.SingleOrDefaultAsync(x => x.AccountId == accountId && x.Name == normalizedName, cancellationToken)
            : db.Mailboxes.SingleOrDefaultAsync(x => x.AccountId == accountId && x.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase), cancellationToken);

    internal static Task EnsureUidNextAtLeastAsync(
        MailDbContext db,
        Mailbox mailbox,
        CancellationToken cancellationToken) =>
        Task.CompletedTask;

    private static async Task<bool> HasChildMailboxAsync(
        MailDbContext db,
        long accountId,
        string mailboxName,
        CancellationToken cancellationToken)
    {
        var prefix = mailboxName + "/";
        return (await db.Mailboxes
                .Where(x => x.AccountId == accountId)
                .Select(x => x.Name)
                .ToListAsync(cancellationToken))
            .Any(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static string SubscriptionAccountPrefix(long accountId) => $"{SubscriptionPrefix}{accountId}.";

    private static string DefaultSubscriptionSeedAccountPrefix(long accountId) =>
        $"{DefaultSubscriptionSeedPrefix}{accountId}.";

    internal static string SubscriptionKey(long accountId, string mailboxName) =>
        SubscriptionAccountPrefix(accountId) + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(MailboxNames.Normalize(mailboxName)));

    internal static string DefaultSubscriptionSeedKey(long accountId, string mailboxName) =>
        DefaultSubscriptionSeedAccountPrefix(accountId) + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(MailboxNames.Normalize(mailboxName)));

    internal static string SuppressedDefaultFolderAccountPrefix(long accountId) =>
        $"{SuppressedDefaultFolderPrefix}{accountId}.";

    internal static string SuppressedDefaultFolderKey(long accountId, string mailboxName) =>
        SuppressedDefaultFolderAccountPrefix(accountId) + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(MailboxNames.Normalize(mailboxName)));

    private async Task<IReadOnlyList<MailboxSummary>> OrderForAccountAsync(
        long accountId,
        IEnumerable<MailboxSummary> mailboxes,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var domainId = await db.Accounts.AsNoTracking().Where(x => x.Id == accountId)
            .Select(x => x.DomainId).SingleAsync(cancellationToken);
        var settings = await systemSettings.GetDomainMailboxSettingsAsync(domainId, cancellationToken, useCache: true);
        var order = settings.DefaultFolders.Select((name, index) => (name, index))
            .ToDictionary(x => x.name, x => x.index, StringComparer.OrdinalIgnoreCase);
        return mailboxes
            .OrderBy(x => order.TryGetValue(x.Name, out var index) ? index : int.MaxValue)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static async Task RenameSubscriptionsAsync(
        MailDbContext db,
        long accountId,
        string oldName,
        string newName,
        bool renameChildren,
        CancellationToken cancellationToken)
    {
        var prefix = SubscriptionAccountPrefix(accountId);
        var rows = await db.SystemSettings
            .Where(x => x.Key.StartsWith(prefix))
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var subscribed = JsonSerializer.Deserialize<string>(row.Value) ?? string.Empty;
            string? replacement = null;
            if (MailboxNames.Equals(subscribed, oldName))
            {
                replacement = newName;
            }
            else if (renameChildren && subscribed.StartsWith(oldName + "/", StringComparison.OrdinalIgnoreCase))
            {
                replacement = newName + subscribed[oldName.Length..];
            }

            if (replacement is null) continue;
            db.SystemSettings.Remove(row);
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SubscriptionKey(accountId, replacement),
                Value = JsonSerializer.Serialize(replacement)
            });
        }
    }

    private static long NewUidValidity()
    {
        while (true)
        {
            var current = Volatile.Read(ref _lastUidValidity);
            var next = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), current + 1);
            if (Interlocked.CompareExchange(ref _lastUidValidity, next, current) == current)
            {
                return next;
            }
        }
    }

    private static IEnumerable<MailboxItem> SelectMessages(
        IReadOnlyList<MailboxMessage> messages,
        string sequenceSet,
        bool useUid)
    {
        var maximum = useUid ? messages.Select(x => x.Uid).DefaultIfEmpty(0).Max() : messages.Count;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            var sequence = index + 1L;
            var value = useUid ? message.Uid : sequence;
            if (SequenceSet.Contains(sequenceSet, value, maximum))
            {
                yield return new MailboxItem(
                    message.Id,
                    sequence,
                    message.Uid,
                    message.Flags,
                    message.ModSeq,
                    message.InternalDate,
                    message.Message?.Size ?? 0,
                    message.Message?.ContentKey ?? string.Empty);
            }
        }
    }

    private static HashSet<string> ParseFlags(string flags) =>
        new(flags.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    private static bool HasFlag(string flags, string flag) => ParseFlags(flags).Contains(flag);

    private async Task StoreFlagsForIdsAsync(
        long mailboxId,
        IReadOnlyCollection<long> mailboxMessageIds,
        Action<HashSet<string>> update,
        CancellationToken cancellationToken)
    {
        var mailboxLock = await MailboxLocks.AcquireAsync(mailboxId, cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await MailboxWriteCoordinator.BeginForMailboxAsync(db, mailboxId, cancellationToken);
            var mailbox = await db.Mailboxes.SingleAsync(x => x.Id == mailboxId, cancellationToken);
            var selectedIds = mailboxMessageIds.ToHashSet();
            var messages = await db.MailboxMessages
                .Where(x => x.MailboxId == mailboxId && selectedIds.Contains(x.Id))
                .ToListAsync(cancellationToken);
            foreach (var message in messages)
            {
                var current = ParseFlags(message.Flags);
                update(current);
                var updated = string.Join(' ', current.Order(StringComparer.OrdinalIgnoreCase));
                if (updated != message.Flags)
                {
                    message.Flags = updated;
                    message.ModSeq = ++mailbox.HighestModSeq;
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            mailboxChanges?.Pulse(mailboxId);
        }
        finally
        {
            mailboxLock.Dispose();
        }
    }

    private static bool TryParseDateSearch(string criteria, out string operatorName, out DateTime date)
    {
        var tokens = criteria.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        operatorName = tokens.Length == 2 ? tokens[0].ToUpperInvariant() : string.Empty;
        date = default;
        return tokens.Length == 2
               && (operatorName is "SINCE" or "BEFORE" or "ON")
               && DateTime.TryParseExact(
                   tokens[1],
                   "d-MMM-yyyy",
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AllowWhiteSpaces,
                   out date);
    }

    private static bool IsSearchNumberSet(string set)
    {
        foreach (var range in set.Split(','))
        {
            var bounds = range.Split(':');
            if (bounds.Length > 2) return false;
            foreach (var bound in bounds)
            {
                if (bound == "*") continue;
                if (bound.Length == 0 || bound[0] == '0' || !bound.All(char.IsAsciiDigit)
                    || !uint.TryParse(bound, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return false;
            }
        }
        return true;
    }

    private static bool TryParseHeaderSearch(string criteria, out string charset, out string headerName, out string needle)
    {
        charset = "UTF-8";
        headerName = "SUBJECT";
        needle = string.Empty;
        var tokens = TokenizeSearchCriteria(criteria);
        var offset = 0;
        if (tokens.Count >= 3 && tokens[0].Equals("CHARSET", StringComparison.OrdinalIgnoreCase))
        {
            charset = tokens[1];
            offset = 2;
        }
        if (tokens.Count - offset == 2 && tokens[offset].ToUpperInvariant() is "SUBJECT" or "FROM" or "TO" or "CC" or "BCC")
        {
            headerName = tokens[offset];
            needle = tokens[offset + 1];
            return true;
        }
        if (tokens.Count - offset == 3 && tokens[offset].Equals("HEADER", StringComparison.OrdinalIgnoreCase))
        {
            headerName = tokens[offset + 1];
            needle = tokens[offset + 2];
            return true;
        }

        return false;
    }

    private static bool MatchesSearchHeaderLine(string name, string normalizedValue, string needle) =>
        (NormalizeSearchText(name) + ": " + normalizedValue).Contains(needle, StringComparison.Ordinal);

    private static bool TryParseTextSearch(string criteria, out string charset, out string needle, out bool includeHeaders)
    {
        var tokens = TokenizeSearchCriteria(criteria);
        charset = "UTF-8";
        needle = string.Empty;
        includeHeaders = false;
        if (tokens.Count == 2 && (tokens[0].Equals("TEXT", StringComparison.OrdinalIgnoreCase)
                                  || tokens[0].Equals("BODY", StringComparison.OrdinalIgnoreCase)))
        {
            includeHeaders = tokens[0].Equals("TEXT", StringComparison.OrdinalIgnoreCase);
            needle = tokens[1];
            return true;
        }

        if (tokens.Count == 4
            && tokens[0].Equals("CHARSET", StringComparison.OrdinalIgnoreCase)
            && (tokens[2].Equals("TEXT", StringComparison.OrdinalIgnoreCase)
                || tokens[2].Equals("BODY", StringComparison.OrdinalIgnoreCase)))
        {
            charset = tokens[1];
            includeHeaders = tokens[2].Equals("TEXT", StringComparison.OrdinalIgnoreCase);
            needle = tokens[3];
            return true;
        }

        return false;
    }

    private static bool IsSupportedSearchCharset(string charset) =>
        charset.Equals("UTF-8", StringComparison.OrdinalIgnoreCase)
        || charset.Equals("US-ASCII", StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeSearchText(string value, bool useAsciiFastPath = true)
    {
        // Every Unicode normalization form leaves ASCII unchanged, and ASCII
        // contains no combining marks. Avoid large intermediate buffers for it.
        if (useAsciiFastPath && value.AsSpan().IndexOfAnyExceptInRange('\0', '\u007f') < 0)
            return value.ToUpperInvariant();
        var compatibility = value.Normalize(NormalizationForm.FormKC).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(compatibility.Length);
        foreach (var character in compatibility)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC).ToUpperInvariant();
    }

    internal static string UnfoldHeaderValue(string value) =>
        value.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal);

    private static bool? TryMatchAsciiBody(MimeMessage message, string needle, CancellationToken token)
    {
        if (message.Body is not TextPart { IsHtml: false, Content: not null } part
            || needle.Length > 4096
            || needle.AsSpan().IndexOfAnyExceptInRange('\0', '\u007f') >= 0) return null;
        var charset = part.ContentType.Charset;
        if (charset is not null && !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
            && !charset.Equals("us-ascii", StringComparison.OrdinalIgnoreCase)) return null;
        using var matcher = new AsciiBodyMatcher(needle, token);
        try { part.Content.DecodeTo(matcher, token); }
        catch (Exception error) when (error is FormatException or IOException or InvalidOperationException) { return null; }
        return matcher.IsAscii ? (needle.Length == 0 || (matcher.HasText && matcher.Found)) : null;
    }

    private sealed class AsciiBodyMatcher(string needle, CancellationToken token) : Stream
    {
        private static readonly System.Buffers.SearchValues<byte> Whitespace = System.Buffers.SearchValues.Create(" \t\r\n\v\f"u8);
        private readonly char[] _buffer = System.Buffers.ArrayPool<char>.Shared.Rent(8192);
        private int _carried;
        public bool IsAscii { get; private set; } = true;
        public bool HasText { get; private set; }
        public bool Found { get; private set; }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            if (buffer.IndexOfAnyExceptInRange((byte)0, (byte)127) >= 0) { IsAscii = false; return; }
            HasText |= buffer.IndexOfAnyExcept(Whitespace) >= 0;
            if (!IsAscii || needle.Length == 0 || Found) return;
            while (!buffer.IsEmpty)
            {
                var count = Math.Min(4096, buffer.Length);
                Encoding.ASCII.GetChars(buffer[..count], _buffer.AsSpan(_carried));
                var text = _buffer.AsSpan(0, _carried + count);
                if (text.Contains(needle.AsSpan(), StringComparison.OrdinalIgnoreCase)) { Found = true; return; }
                _carried = Math.Min(needle.Length - 1, text.Length);
                text[^_carried..].CopyTo(_buffer);
                buffer = buffer[count..];
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) System.Buffers.ArrayPool<char>.Shared.Return(_buffer);
            base.Dispose(disposing);
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    internal static string ExtractSearchableBody(MimeMessage message, bool cacheDecodedBodies = true)
    {
        var values = new List<string>();
        var textBody = message.TextBody;
        if (!string.IsNullOrWhiteSpace(textBody))
        {
            values.Add(cacheDecodedBodies ? textBody : message.TextBody!);
        }

        var htmlBody = message.HtmlBody;
        if (!string.IsNullOrWhiteSpace(htmlBody))
        {
            values.Add(StripHtml(cacheDecodedBodies ? htmlBody : message.HtmlBody!));
        }

        if (values.Count == 0 && message.Body is not null)
        {
            CollectTextParts(message.Body, values);
        }

        return string.Join('\n', values.Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    private static void CollectTextParts(MimeEntity entity, List<string> values)
    {
        if (entity is TextPart textPart)
        {
            try
            {
                var text = textPart.IsHtml ? StripHtml(textPart.Text) : textPart.Text;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    values.Add(text);
                }
            }
            catch (Exception) when (textPart.Content is not null)
            {
                using var memory = new MemoryStream();
                textPart.Content.DecodeTo(memory);
                var fallback = Encoding.UTF8.GetString(memory.ToArray());
                if (!string.IsNullOrWhiteSpace(fallback))
                {
                    values.Add(textPart.IsHtml ? StripHtml(fallback) : fallback);
                }
            }
        }
        else if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
            {
                CollectTextParts(child, values);
            }
        }
        else if (entity is MessagePart { Message.Body: not null } messagePart)
        {
            CollectTextParts(messagePart.Message.Body, values);
        }
    }

    private static string StripHtml(string html)
    {
        var withoutDangerousBlocks = HtmlStyleRegex().Replace(HtmlScriptRegex().Replace(html, " "), " ");
        var builder = new StringBuilder(withoutDangerousBlocks.Length);
        var inTag = false;
        foreach (var character in withoutDangerousBlocks)
        {
            if (character == '<')
            {
                inTag = true;
                builder.Append(' ');
                continue;
            }

            if (character == '>')
            {
                inTag = false;
                builder.Append(' ');
                continue;
            }

            if (!inTag)
            {
                builder.Append(character);
            }
        }

        return WebUtility.HtmlDecode(builder.ToString());
    }

    [GeneratedRegex(@"<script\b[^>]*>.*?</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlScriptRegex();

    [GeneratedRegex(@"<style\b[^>]*>.*?</style>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlStyleRegex();

    private static IReadOnlyList<string> TokenizeSearchCriteria(string criteria)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var started = false;
        var escaped = false;
        foreach (var character in criteria)
        {
            if (escaped)
            {
                current.Append(character);
                escaped = false;
                continue;
            }

            if (quoted && character == '\\')
            {
                escaped = true;
                continue;
            }

            if (character == '"')
            {
                started = true;
                quoted = !quoted;
                continue;
            }

            if (!quoted && char.IsWhiteSpace(character))
            {
                if (started)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    started = false;
                }

                continue;
            }

            started = true;
            current.Append(character);
        }

        if (quoted || escaped) throw new FormatException("Unterminated SEARCH string.");
        if (started)
        {
            result.Add(current.ToString());
        }

        return result;
    }
}

internal static class SequenceSet
{
    public static bool Contains(string expression, long value, long maximum)
    {
        return Contains(ParseRanges(expression, maximum), value);
    }

    public static IReadOnlyList<(long Start, long End)> ParseRanges(string expression, long maximum) =>
        expression.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(segment =>
            {
                var range = segment.Split(':', 2);
                var start = Parse(range[0], maximum);
                var end = range.Length == 1 ? start : Parse(range[1], maximum);
                return (Math.Min(start, end), Math.Max(start, end));
            }).ToArray();

    public static IReadOnlyList<(long Start, long End)> MergeRanges(IReadOnlyList<(long Start, long End)> ranges)
    {
        var merged = new List<(long Start, long End)>();
        foreach (var range in ranges.OrderBy(x => x.Start).ThenBy(x => x.End))
        {
            if (merged.Count > 0 && (range.Start <= merged[^1].End
                || merged[^1].End != long.MaxValue && range.Start == merged[^1].End + 1))
            {
                var previous = merged[^1];
                merged[^1] = (previous.Start, Math.Max(previous.End, range.End));
            }
            else merged.Add(range);
        }
        return merged;
    }

    public static bool Contains(IReadOnlyList<(long Start, long End)> ranges, long value) =>
        ranges.Any(range => value >= range.Start && value <= range.End);

    private static long Parse(string value, long maximum) =>
        value == "*" ? maximum : long.TryParse(value, out var parsed) ? parsed : -1;
}
