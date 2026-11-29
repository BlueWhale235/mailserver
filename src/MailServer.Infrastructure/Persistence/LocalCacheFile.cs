using Microsoft.Data.Sqlite;

namespace MailServer.Infrastructure;

internal static class LocalCacheFile
{
    internal const string DirectoryName = "cache";

    public static SqliteConnectionStringBuilder Connection(string directory, string fileName = "cache.db") => new()
    {
        DataSource = Path.GetFullPath(Path.Combine(directory, fileName)),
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
