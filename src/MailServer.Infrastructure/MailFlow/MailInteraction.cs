using MailServer.Domain;
using Microsoft.EntityFrameworkCore;

namespace MailServer.Infrastructure;

// Account-scoped state is committed together with the corresponding mail submission.
public sealed class MailInteraction
{
    public required string Key { get; init; }
    public required long AccountId { get; init; }
    public required string Kind { get; init; }
    public required string Payload { get; set; }
    public long Version { get; set; }
    internal static async Task ApplyAsync(MailDbContext db, InteractionWrite change, CancellationToken token)
    {
        var key = KeyFor(change.AccountId, change.Kind, change.Identifier);
        var row = await db.MailInteractions.FindAsync([key], token);
        if ((row?.Version ?? 0) != change.ExpectedVersion)
            throw new DbUpdateConcurrencyException("Mail interaction was updated by another session.");
        if (row is null)
        {
            row = new MailInteraction { Key = key, AccountId = change.AccountId, Kind = change.Kind, Payload = change.Payload };
            db.MailInteractions.Add(row);
        }
        row.Payload = change.Payload;
        row.Version++;
    }

    public static string KeyFor(long accountId, string kind, string identifier) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{accountId}:{kind}:{identifier}")));
}
