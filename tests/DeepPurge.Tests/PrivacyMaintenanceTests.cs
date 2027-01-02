using System.Text.Json;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using Xunit;

namespace DeepPurge.Tests;

public class PrivacyMaintenanceTests
{
    [Fact]
    public void Apply_prunes_expired_logs_activity_and_manifests()
    {
        var dir = CreateTempDir();
        var now = new DateTime(2026, 6, 29, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            var oldLog = Path.Combine(dir, "deeppurge.log");
            var recentLog = Path.Combine(dir, "deeppurge.log.1");
            File.WriteAllText(oldLog, @"old C:\Users\Alice\AppData\Local\Temp\a.tmp");
            File.WriteAllText(recentLog, @"recent C:\Users\Alice\Downloads\b.tmp");
            File.SetLastWriteTimeUtc(oldLog, now.AddDays(-20));
            File.SetLastWriteTimeUtc(recentLog, now.AddDays(-1));

            var oldManifest = Path.Combine(dir, "deletions-2026-01-01.jsonl");
            var recentManifest = Path.Combine(dir, "deletions-2026-06-28.jsonl");
            File.WriteAllText(oldManifest, "{}");
            File.WriteAllText(recentManifest, "{}");

            var activityPath = Path.Combine(dir, "activity.jsonl");
            File.WriteAllLines(activityPath, new[]
            {
                JsonSerializer.Serialize(new ActivityEntry(now.AddDays(-30), "clean", @"Deleted C:\Users\Alice\old.tmp", 1, 1, false)),
                JsonSerializer.Serialize(new ActivityEntry(now.AddDays(-1), "clean", @"Deleted C:\Users\Alice\new.tmp", 1, 1, false)),
            });

            var settings = new AppSettings
            {
                RetentionDaysLogs = 7,
                RetentionDaysActivity = 7,
                RetentionDaysDeletionManifests = 7,
                ScrubSensitivePathsInReports = true,
            };

            var dryRun = PrivacyMaintenance.Apply(settings, dryRun: true, logsDirectory: dir, nowUtc: now);
            Assert.Equal(2, dryRun.FilesDeleted);
            Assert.Equal(1, dryRun.ActivityEntriesDeleted);
            Assert.True(File.Exists(oldLog));
            Assert.True(File.Exists(oldManifest));

            var result = PrivacyMaintenance.Apply(settings, logsDirectory: dir, nowUtc: now);

            Assert.Equal(2, result.FilesDeleted);
            Assert.Equal(1, result.LogFilesDeleted);
            Assert.Equal(1, result.DeletionManifestsDeleted);
            Assert.Equal(1, result.ActivityEntriesDeleted);
            Assert.False(File.Exists(oldLog));
            Assert.False(File.Exists(oldManifest));
            Assert.True(File.Exists(recentLog));
            Assert.True(File.Exists(recentManifest));

            var retainedActivity = File.ReadAllText(activityPath);
            Assert.DoesNotContain("old.tmp", retainedActivity);
            Assert.DoesNotContain("Users", retainedActivity);
            Assert.DoesNotContain("Alice", retainedActivity);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Zero_retention_keeps_files_until_user_changes_policy()
    {
        var dir = CreateTempDir();
        var now = new DateTime(2026, 6, 29, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            var oldLog = Path.Combine(dir, "deeppurge.log");
            var oldManifest = Path.Combine(dir, "deletions-2026-01-01.jsonl");
            File.WriteAllText(oldLog, "old");
            File.WriteAllText(oldManifest, "{}");
            File.SetLastWriteTimeUtc(oldLog, now.AddYears(-1));

            var settings = new AppSettings
            {
                RetentionDaysLogs = 0,
                RetentionDaysActivity = 0,
                RetentionDaysDeletionManifests = 0,
            };

            var result = PrivacyMaintenance.Apply(settings, logsDirectory: dir, nowUtc: now);

            Assert.Equal(0, result.FilesDeleted);
            Assert.True(File.Exists(oldLog));
            Assert.True(File.Exists(oldManifest));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Redactor_masks_absolute_local_paths()
    {
        var redacted = PrivacyRedactor.RedactPaths(@"See C:\Users\Alice\AppData\Local\DeepPurge\Logs\activity.jsonl");

        Assert.DoesNotContain(@"C:\Users\Alice", redacted);
        Assert.Contains("<local-path>", redacted);
    }

    [Fact]
    public void Forward_slash_and_file_url_profile_paths_are_redacted()
    {
        var identity = new RedactionIdentity(
            new[] { (@"C:\Users\ayşe.CORP", "%USERPROFILE%") },
            new[] { "ayse" },
            "DESK-1");
        var text = string.Join("\n",
            "Config C:/Users/ayşe.CORP/AppData/x.json",
            "Opened file:///C:/Users/İlker/Downloads/report.html",
            @"Mixed C:\Users\Jane Roe/Desktop\y.lnk",
            "Tool D:/Tools/bin/app.exe");

        var redacted = PrivacyRedactor.RedactPaths(text, identity);

        Assert.DoesNotContain("ayşe", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("İlker", redacted);
        Assert.DoesNotContain("Jane Roe", redacted);
        Assert.DoesNotContain("D:/Tools", redacted);
        Assert.Contains("%USERPROFILE%/AppData/x.json", redacted);
        Assert.Contains("file:///<local-path>", redacted);
    }

    [Fact]
    public void A_bundle_for_a_profile_with_a_space_keeps_no_name_machine_or_sid()
    {
        var identity = new RedactionIdentity(
            new[] { (@"C:\Users\First Last", "%USERPROFILE%"), (@"C:\Users\First Last\AppData\Local", "%LOCALAPPDATA%") },
            new[] { "admin2", "First Last" },
            "DESK-7Q2X");
        var text = string.Join("\n",
            @"Deleted C:\Users\First Last\AppData\Local\Temp\a b.tmp",
            @"Scanned C:\Users\First Last\Documents\notes.txt",
            @"Other account: C:\Users\Jane Roe\Desktop\x.lnk",
            "Signed in as First Last on DESK-7Q2X (desk-7q2x.contoso.local)",
            "Owner S-1-5-21-1004336348-1177238915-682003330-1001 and S-1-12-1-3570128491-1234567890-1122334455-9876",
            "Well-known S-1-5-18 stays");

        var redacted = PrivacyRedactor.RedactPaths(text, identity);

        Assert.DoesNotContain("First Last", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Jane Roe", redacted);
        Assert.DoesNotContain("DESK-7Q2X", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("S-1-5-21-", redacted);
        Assert.DoesNotContain("S-1-12-1-", redacted);
        Assert.Contains(@"%LOCALAPPDATA%\Temp\a b.tmp", redacted);
        Assert.Contains("S-1-5-18", redacted);

        // The bundle's last pass runs the same scrub over every section it wrote.
        var dir = CreateTempDir();
        try
        {
            var machine = Environment.MachineName;
            File.WriteAllText(Path.Combine(dir, "app-summary.txt"), $"Host {machine} S-1-5-21-1-2-3-500");
            SupportBundleExporter.FinalRedactionPass(dir);
            var written = File.ReadAllText(Path.Combine(dir, "app-summary.txt"));
            Assert.DoesNotContain(machine, written, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("S-1-5-21-", written);
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public void Scan_diagnostics_outside_the_log_window_are_deleted()
    {
        var dir = CreateTempDir();
        var now = new DateTime(2026, 6, 29, 12, 0, 0, DateTimeKind.Utc);
        try
        {
            var expired = Path.Combine(dir, "scan-diagnostics-2026-06-01.jsonl");
            var edge = Path.Combine(dir, "scan-diagnostics-2026-06-22.jsonl");
            var today = Path.Combine(dir, "scan-diagnostics-2026-06-29.jsonl");
            var undated = Path.Combine(dir, "scan-diagnostics-latest.jsonl");
            foreach (var file in new[] { expired, edge, today, undated }) File.WriteAllText(file, "{}");

            var result = PrivacyMaintenance.Apply(
                new AppSettings { RetentionDaysLogs = 7, RetentionDaysActivity = 0, RetentionDaysDeletionManifests = 0 },
                logsDirectory: dir,
                nowUtc: now);

            Assert.Equal(1, result.DiagnosticsFilesDeleted);
            Assert.False(File.Exists(expired));
            Assert.True(File.Exists(edge));
            Assert.True(File.Exists(today));
            Assert.True(File.Exists(undated));
        }
        finally { TryDeleteDir(dir); }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DeepPurgePrivacyTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
