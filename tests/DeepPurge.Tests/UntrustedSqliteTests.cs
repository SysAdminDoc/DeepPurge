using System.Security.Cryptography;
using DeepPurge.Core.Privacy;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DeepPurge.Tests;

public class UntrustedSqliteTests
{
    private static string NewDatabase(int rows)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "sqlite-tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".db");
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA page_size=1024; CREATE TABLE cookies(host_key TEXT, value TEXT);";
            cmd.ExecuteNonQuery();
            using var tx = conn.BeginTransaction();
            for (var i = 0; i < rows; i++)
            {
                using var insert = conn.CreateCommand();
                insert.CommandText = "INSERT INTO cookies VALUES ($h, $v)";
                insert.Parameters.AddWithValue("$h", $"site{i}.example");
                insert.Parameters.AddWithValue("$v", new string('x', 200));
                insert.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return path;
    }

    [Fact]
    public void Connections_use_the_patched_engine_with_untrusted_database_hardening()
    {
        var path = NewDatabase(rows: 1);
        try
        {
            using var conn = UntrustedSqlite.Open(path, readOnly: true);
            string Scalar(string sql)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToString(cmd.ExecuteScalar())!;
            }

            Assert.Equal("3.55.0", Scalar("SELECT sqlite_version()"));
            Assert.Equal("0", Scalar("PRAGMA trusted_schema"));
            Assert.Equal("1", Scalar("PRAGMA cell_size_check"));
            Assert.Equal("0", Scalar("PRAGMA mmap_size"));
            Assert.True(UntrustedSqlite.IsDefensive(conn));
            Assert.False(new SqliteConnectionStringBuilder(conn.ConnectionString).Pooling);
            Assert.Null(UntrustedSqlite.QuickCheck(conn));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_damaged_cookie_database_is_reported_and_left_unmodified()
    {
        var path = NewDatabase(rows: 200);
        try
        {
            // Scribble over the middle of the table's b-tree pages.
            var bytes = File.ReadAllBytes(path);
            for (var i = 3 * 1024; i < 12 * 1024 && i < bytes.Length; i += 7) bytes[i] = 0xFF;
            File.WriteAllBytes(path, bytes);
            var before = SHA256.HashData(File.ReadAllBytes(path));

            var result = CookieDomainCleaner.CleanChromium(path, Array.Empty<string>(), dryRun: false, "Test");

            Assert.True(result.Skipped);
            Assert.Contains("left as is", result.SkipReason);
            Assert.Equal(0, result.DeletedCookies);
            Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(path)));
        }
        finally { File.Delete(path); }
    }
}
