using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MySql.EntityFrameworkCore.Extensions;

namespace MailServer.Infrastructure;

internal static class IdCollectionQuery
{
    internal static IQueryable<TEntity> WhereIdIn<TEntity>(this IQueryable<TEntity> query, MailDbContext db,
        Guid[] ids, string property = "Id") where TEntity : class
    {
        if (ids.Length == 0) return query.Where(_ => false);
        if (!db.Database.IsMySql())
            return query.Where(entity => ids.Contains(EF.Property<Guid>(entity, property)));

        // Connector/NET does not reliably translate a Guid collection in an IN predicate.
        // JSON_TABLE keeps the IDs in one bound parameter and matches them in the database.
        var selected = db.Database.SqlQuery<Guid>($"""
            SELECT ids.Id AS Value
            FROM JSON_TABLE({JsonSerializer.Serialize(ids)}, '$[*]' COLUMNS (Id CHAR(36) PATH '$')) AS ids
            """);
        return query.Where(entity => selected.Any(id => id == EF.Property<Guid>(entity, property)));
    }
}
