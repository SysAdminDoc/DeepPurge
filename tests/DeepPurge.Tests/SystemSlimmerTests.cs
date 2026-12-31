using DeepPurge.Core.Cleaning;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public sealed class SystemSlimmerTests
{
    [Fact]
    public void Only_files_older_than_the_cutoff_are_listed_and_removed()
    {
        var root = Path.Combine(Path.GetTempPath(), "dp-slim-" + Guid.NewGuid().ToString("N"));
        try
        {
            var logs = Path.Combine(root, "Logs", "CBS");
            Directory.CreateDirectory(logs);
            var oldFile = Path.Combine(logs, "old.log");
            var newFile = Path.Combine(logs, "new.log");
            File.WriteAllText(oldFile, new string('o', 100));
            File.WriteAllText(newFile, new string('n', 40));
            var now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(oldFile, now.AddDays(-30));
            File.SetLastWriteTimeUtc(newFile, now.AddHours(-1));
            var cutoff = now.AddDays(-SystemSlimmer.MinAgeDays);

            var items = SystemSlimmer.Scan(
                new[] { new SlimCandidate("Test Logs", "logs", "Logs", Path.Combine(root, "Logs")) },
                cutoff);

            var item = Assert.Single(items);
            Assert.False(item.IsSelected);
            Assert.Equal(100, item.SizeBytes);

            item.IsSelected = true;
            var summary = SystemSlimmer.Delete(
                items,
                new DeleteOptions(DryRun: false, SecureDelete: false, UseRecycleBin: false),
                cutoff);

            Assert.Equal(1, summary.ItemsConfirmed);
            Assert.False(File.Exists(oldFile));
            Assert.True(File.Exists(newFile));
            Assert.True(Directory.Exists(logs));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Default_list_has_no_public_or_system_app_folders_and_patch_cache_is_report_only()
    {
        var candidates = SystemSlimmer.DefaultCandidates();
        var publicRoot = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
        var usersPublic = Path.GetDirectoryName(publicRoot)!;

        Assert.DoesNotContain(candidates, c => c.Path.StartsWith(usersPublic, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(candidates, c => c.Path.Contains(@"\SystemApps", StringComparison.OrdinalIgnoreCase));

        var patchCache = Assert.Single(candidates, c => c.Path.EndsWith(@"\Installer\$PatchCache$", StringComparison.OrdinalIgnoreCase));
        Assert.True(patchCache.ReportOnly);
        Assert.False(SafetyGuard.IsPathSafeToDelete(patchCache.Path));
        Assert.False(SafetyGuard.IsPathSafeToDelete(Path.Combine(patchCache.Path, "Managed", "x.msp")));

        var reportOnly = new SlimmableComponent("Patch cache", "info", "System", patchCache.Path, 10, isSelected: true, isReportOnly: true);
        Assert.False(reportOnly.IsSelected);
        reportOnly.IsSelected = true;
        Assert.False(reportOnly.IsSelected);
    }
}
