using Microsoft.Data.Sqlite;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Privacy;

public sealed record CookieCleanResult(
    string BrowserProfile,
    string DatabasePath,
    int TotalCookies,
    int PreservedCookies,
    int DeletedCookies,
    bool DryRun,
    bool Skipped,
    string? SkipReason,
    string? BackupPath = null);

public static class CookieDomainCleaner
{
    /// <summary>
    /// SQLite's side files for a database. They're copied with it, so a
    /// backup holds whatever the database hadn't written back yet.
    /// </summary>
    internal static readonly string[] CompanionSuffixes = { "-journal", "-wal" };

    public static CookieCleanResult CleanChromium(
        string cookieDbPath,
        IReadOnlyList<string> whitelistedDomains,
        bool dryRun,
        string browserProfile)
    {
        return CleanDatabase(cookieDbPath, whitelistedDomains, dryRun, browserProfile,
            table: "cookies", domainColumn: "host_key");
    }

    public static CookieCleanResult CleanFirefox(
        string cookieDbPath,
        IReadOnlyList<string> whitelistedDomains,
        bool dryRun,
        string browserProfile)
    {
        return CleanDatabase(cookieDbPath, whitelistedDomains, dryRun, browserProfile,
            table: "moz_cookies", domainColumn: "host");
    }

    /// <summary>
    /// Copies the database and its journal or WAL into the backups folder
    /// under a name that carries the browser profile and the time, so every
    /// profile keeps its own backup. Returns the database copy's path.
    /// </summary>
    internal static string BackUp(string dbPath, string browserProfile)
    {
        var prefix = $"cookies_{SafeName(browserProfile)}_{DateTime.Now:yyyyMMdd-HHmmss-fff}_";
        var fileName = Path.GetFileName(dbPath);
        var backupPath = DataPaths.InDataFolder(DataPaths.Backups, prefix + fileName + ".bak");
        File.Copy(dbPath, backupPath, overwrite: false);
        foreach (var suffix in CompanionSuffixes)
        {
            var companion = dbPath + suffix;
            if (File.Exists(companion))
                File.Copy(companion, DataPaths.InDataFolder(DataPaths.Backups, prefix + fileName + suffix + ".bak"), overwrite: false);
        }
        return backupPath;
    }

    private static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray();
        var name = new string(chars).Trim('-', '.');
        return name.Length == 0 ? "profile" : name.Length > 80 ? name[..80] : name;
    }

    private static CookieCleanResult CleanDatabase(
        string dbPath,
        IReadOnlyList<string> domains,
        bool dryRun,
        string browserProfile,
        string table,
        string domainColumn)
    {
        if (!File.Exists(dbPath))
            return new(browserProfile, dbPath, 0, 0, 0, dryRun, true, "Database not found");

        string backupPath = "";
        try
        {
            using var conn = UntrustedSqlite.Open(dbPath, readOnly: dryRun);

            // A damaged database is reported and left exactly as it is.
            if (UntrustedSqlite.QuickCheck(conn) is { } problem)
                return new(browserProfile, dbPath, 0, 0, 0, dryRun, true,
                    $"The cookie database failed SQLite's integrity check, so it was left as is: {problem}");

            int total = CountRows(conn, table);
            if (total == 0)
                return new(browserProfile, dbPath, 0, 0, 0, dryRun, false, null);

            var preserved = CountPreserved(conn, table, domainColumn, domains);
            var toDelete = total - preserved;

            if (!dryRun && toDelete > 0)
            {
                backupPath = BackUp(dbPath, browserProfile);
                DeleteNonWhitelisted(conn, table, domainColumn, domains);
            }

            return new(browserProfile, dbPath, total, preserved, toDelete, dryRun, false, null,
                backupPath.Length > 0 ? backupPath : null);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 5) // SQLITE_BUSY
        {
            return new(browserProfile, dbPath, 0, 0, 0, dryRun, true,
                "Database locked — close the browser and retry");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is UntrustedSqlite.SQLITE_CORRUPT or UntrustedSqlite.SQLITE_NOTADB)
        {
            return new(browserProfile, dbPath, 0, 0, 0, dryRun, true,
                $"The cookie database is damaged, so it was left as is: {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Warn($"CookieDomainCleaner: {browserProfile}: {ex.Message}");
            return new(browserProfile, dbPath, 0, 0, 0, dryRun, true, ex.Message);
        }
    }

    private static int CountRows(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM [{table}]";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static int CountPreserved(
        SqliteConnection conn, string table, string domainColumn,
        IReadOnlyList<string> domains)
    {
        if (domains.Count == 0) return 0;

        var where = BuildDomainWhereClause(domainColumn, domains);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM [{table}] WHERE {where}";
        AddDomainParameters(cmd, domains);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void DeleteNonWhitelisted(
        SqliteConnection conn, string table, string domainColumn,
        IReadOnlyList<string> domains)
    {
        var where = BuildDomainWhereClause(domainColumn, domains);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DELETE FROM [{table}] WHERE NOT ({where})";
        AddDomainParameters(cmd, domains);
        cmd.ExecuteNonQuery();
    }

    private static string BuildDomainWhereClause(string col, IReadOnlyList<string> domains)
    {
        var clauses = new List<string>();
        for (int i = 0; i < domains.Count; i++)
        {
            clauses.Add($"[{col}] = @d{i} OR [{col}] LIKE @dp{i}");
        }
        return string.Join(" OR ", clauses);
    }

    private static void AddDomainParameters(SqliteCommand cmd, IReadOnlyList<string> domains)
    {
        for (int i = 0; i < domains.Count; i++)
        {
            var domain = domains[i].TrimStart('.');
            cmd.Parameters.AddWithValue($"@d{i}", domain);
            cmd.Parameters.AddWithValue($"@dp{i}", $"%.{domain}");
        }
    }
}
