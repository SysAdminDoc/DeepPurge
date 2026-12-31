using Microsoft.Data.Sqlite;

namespace DeepPurge.Core.Privacy;

/// <summary>
/// Opens SQLite files DeepPurge didn't write (browser cookie and history
/// databases) with SQLite's hardening for untrusted databases: no pooling,
/// DEFENSIVE on, untrusted schema functions off, cell size checks on and
/// memory mapping off.
/// See https://sqlite.org/security.html ("Untrusted SQLite Database Files").
/// </summary>
internal static class UntrustedSqlite
{
    private const int SQLITE_DBCONFIG_DEFENSIVE = 1010;
    internal const int SQLITE_CORRUPT = 11;
    internal const int SQLITE_NOTADB = 26;

    public static SqliteConnection Open(string path, bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false,
        };
        var conn = new SqliteConnection(builder.ToString());
        try
        {
            conn.Open();
            var rc = SQLitePCL.raw.sqlite3_db_config(conn.Handle, SQLITE_DBCONFIG_DEFENSIVE, 1, out var enabled);
            if (rc != 0 || enabled != 1)
                throw new InvalidOperationException($"SQLite refused DEFENSIVE mode (error {rc}).");

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA cell_size_check=ON; PRAGMA mmap_size=0;";
            cmd.ExecuteNonQuery();
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    /// <summary>True when the DEFENSIVE flag is on for this connection.</summary>
    internal static bool IsDefensive(SqliteConnection conn)
        => SQLitePCL.raw.sqlite3_db_config(conn.Handle, SQLITE_DBCONFIG_DEFENSIVE, -1, out var enabled) == 0 && enabled == 1;

    /// <summary>
    /// Runs <c>PRAGMA quick_check</c>. Returns null when the database is
    /// intact, otherwise the first problem SQLite reported.
    /// </summary>
    public static string? QuickCheck(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return "quick_check returned nothing";
            var first = reader.GetString(0);
            return string.Equals(first, "ok", StringComparison.OrdinalIgnoreCase) ? null : first;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SQLITE_CORRUPT or SQLITE_NOTADB)
        {
            return ex.Message;
        }
    }
}
