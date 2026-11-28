using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace MailServer.Infrastructure;

internal static class LocalCacheFile
{
    public static SqliteConnectionStringBuilder Connection(IConfiguration configuration) => new()
    {
        DataSource = Path.GetFullPath(Path.Combine(configuration["AccountLoginCache:Directory"] ?? "cache", "cache.db")),
        Mode = SqliteOpenMode.ReadWrite,
        DefaultTimeout = 1
    };

    public static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static SqliteConnection Open(string connectionString)
    {
        SqliteNative.Initialize();
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public static bool IsUnavailable(Exception error) =>
        error is SqliteException or IOException or UnauthorizedAccessException;
}
