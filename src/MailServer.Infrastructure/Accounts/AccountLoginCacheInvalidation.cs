using System.Data.Common;
using MailServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MailServer.Infrastructure;

internal sealed class AccountLoginCacheInvalidation(AccountLoginCache cache) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData, InterceptionResult<int> result)
    {
        InvalidateAsync(eventData.Context, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await InvalidateAsync(eventData.Context, cancellationToken);
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        ReleaseAfterSave(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(SavedChanges(eventData, result));

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => ReleaseAfterSave(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesFailed(eventData);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => ReleaseAfterSave(eventData.Context);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesCanceled(eventData);
        return Task.CompletedTask;
    }

    private async Task InvalidateAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context is not MailDbContext db) return;

        var accounts = db.ChangeTracker.Entries<MailAccount>()
            .Where(entry => AffectsLogin(entry, nameof(MailAccount.PasswordHash), nameof(MailAccount.IsEnabled),
                nameof(MailAccount.DeletedAt), nameof(MailAccount.LocalPart), nameof(MailAccount.DomainId)))
            .Select(entry => entry.Entity.Id).ToArray();
        var domains = db.ChangeTracker.Entries<MailDomain>()
            .Where(entry => AffectsLogin(entry, nameof(MailDomain.IsActive), nameof(MailDomain.DeletedAt), nameof(MailDomain.Name)))
            .SelectMany(entry => new[] { entry.OriginalValues.GetValue<string>(nameof(MailDomain.Name)), entry.Entity.Name })
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (accounts.Length == 0 && domains.Length == 0) return;

        if (db.LoginCacheLock is not null)
        {
            cache.Invalidate(accounts, domains);
            return;
        }

        var gate = await cache.LockForInvalidationAsync(cancellationToken).ConfigureAwait(false);
        if (gate is null) return;
        try
        {
            cache.Invalidate(accounts, domains);
            db.LoginCacheLock = gate;
            db.HoldLoginCacheLockForTransaction = db.Database.CurrentTransaction is not null;
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    private static bool AffectsLogin(EntityEntry entry, params string[] properties) =>
        entry.State == EntityState.Deleted
        || (entry.State == EntityState.Modified && properties.Any(property => entry.Property(property).IsModified));

    private static void ReleaseAfterSave(DbContext? context)
    {
        if (context is MailDbContext { HoldLoginCacheLockForTransaction: false } db)
            db.ReleaseLoginCacheLock();
    }

    internal sealed class TransactionEnd : DbTransactionInterceptor
    {
        public static readonly TransactionEnd Instance = new();

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
            ReleaseAfterTransaction(eventData.Context);

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            TransactionCommitted(transaction, eventData);
            return Task.CompletedTask;
        }

        public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
            ReleaseAfterTransaction(eventData.Context);

        public override Task TransactionRolledBackAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            TransactionRolledBack(transaction, eventData);
            return Task.CompletedTask;
        }

        private static void ReleaseAfterTransaction(DbContext? context)
        {
            if (context is MailDbContext { HoldLoginCacheLockForTransaction: true } db)
                db.ReleaseLoginCacheLock();
        }
    }
}
