using Microsoft.Data.Sqlite;

namespace MailServer.Infrastructure;

public sealed record MonitorPoint(DateTimeOffset At, int? Cpu, int? Memory, double? Read, double? Write, double? Receive, double? Send);

public sealed class MonitorHistoryFile
{
    private readonly SqliteConnectionStringBuilder connection;

    public MonitorHistoryFile() : this(LocalCacheFile.DirectoryName) { }

    internal MonitorHistoryFile(string directory)
    {
        connection = LocalCacheFile.Connection(directory, "monitor.db");
        connection.Mode = SqliteOpenMode.ReadWriteCreate;
        connection.Pooling = false;
    }

    public MonitorPoint[] Save(IEnumerable<MonitorPoint> samples, DateTimeOffset now, bool restore)
    {
        LocalCacheFile.CreateDirectory(Path.GetDirectoryName(connection.DataSource)!);
        using var db = LocalCacheFile.Open(connection.ConnectionString);
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS samples (at INTEGER PRIMARY KEY, cpu INTEGER, memory INTEGER,
                disk_read REAL, disk_write REAL, received REAL, sent REAL);
            DELETE FROM samples WHERE at < $cutoff;
            """;
        var cutoff = now.AddHours(-24);
        command.Parameters.AddWithValue("$cutoff", cutoff.UtcTicks);
        command.ExecuteNonQuery();
        command.CommandText = "INSERT OR REPLACE INTO samples VALUES ($at,$cpu,$memory,$read,$write,$receive,$send)";
        foreach (var sample in samples.Where(p => p.At >= cutoff))
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$at", sample.At.UtcTicks);
            command.Parameters.AddWithValue("$cpu", (object?)sample.Cpu ?? DBNull.Value);
            command.Parameters.AddWithValue("$memory", (object?)sample.Memory ?? DBNull.Value);
            command.Parameters.AddWithValue("$read", (object?)sample.Read ?? DBNull.Value);
            command.Parameters.AddWithValue("$write", (object?)sample.Write ?? DBNull.Value);
            command.Parameters.AddWithValue("$receive", (object?)sample.Receive ?? DBNull.Value);
            command.Parameters.AddWithValue("$send", (object?)sample.Send ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        var history = new List<MonitorPoint>();
        if (restore)
        {
            command.Parameters.Clear();
            command.CommandText = "SELECT at,cpu,memory,disk_read,disk_write,received,sent FROM samples WHERE at <= $now ORDER BY at";
            command.Parameters.AddWithValue("$now", now.UtcTicks);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                double? Rate(int i) => reader.IsDBNull(i) ? null : Math.Truncate(reader.GetDouble(i));
                history.Add(new(new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero),
                    reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    Rate(3), Rate(4), Rate(5), Rate(6)));
            }
        }
        transaction.Commit();
        return history.ToArray();
    }
}
