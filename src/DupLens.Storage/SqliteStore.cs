using Microsoft.Data.Sqlite;

namespace DupLens.Storage;

/// <summary>Shared SQLite plumbing (connection open + WAL + Exec + dispose) for the unit cache and
/// the vector cache — removes the duplicated ctor/Exec boilerplate.</summary>
public abstract class SqliteStore : IDisposable
{
    protected SqliteConnection Db { get; }

    /// <param name="dbPath">Null keeps the data in memory until the store is disposed.</param>
    protected SqliteStore(string? dbPath)
    {
        if (dbPath is not null) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        Db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath ?? ":memory:" }.ConnectionString);
        Db.Open();
        Exec("PRAGMA journal_mode=WAL;");
    }

    protected void Exec(string sql)
    {
        using var cmd = Db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        Db.Dispose();
        GC.SuppressFinalize(this);
    }
}
