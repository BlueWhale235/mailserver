using Microsoft.Data.Sqlite;
using MySql.Data.MySqlClient;

namespace MailServer.Infrastructure;

public static class DatabaseFailurePolicy
{
    public static bool IsConcurrencyConflict(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteErrorCode: 5 or 6 }
                or MySqlException { Number: 1205 or 1213 }) return true;
        }
        return false;
    }

    internal static async Task<T> RetryMySqlTransactionAsync<T>(
        Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await operation();
            }
            catch (Exception exception) when (attempt < 4 && IsRetryableMySqlFailure(exception))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt + Random.Shared.Next(25)), cancellationToken);
            }
        }
    }

    private static bool IsRetryableMySqlFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is MySqlException { Number: 1205 or 1213 })
                return true;
        }
        return false;
    }
}
