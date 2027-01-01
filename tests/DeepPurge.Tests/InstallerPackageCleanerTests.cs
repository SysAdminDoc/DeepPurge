using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.FileSystem;
using DeepPurge.Core.Safety;

namespace DeepPurge.Tests;

public sealed class InstallerPackageCleanerTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Local);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeepPurge-Tests", "msi-" + Guid.NewGuid().ToString("N"));
    private readonly string _installer;
    private readonly string _backup;

    public InstallerPackageCleanerTests()
    {
        _installer = Path.Combine(_root, "Installer");
        _backup = Path.Combine(_root, "InstallerPackageBackups");
        Directory.CreateDirectory(Path.Combine(_installer, "$PatchCache$"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Package(string relative, int ageDays)
    {
        var path = Path.Combine(_installer, relative);
        File.WriteAllText(path, relative);
        File.SetLastWriteTime(path, Now.AddDays(-ageDays));
        return path;
    }

    private InstallerCacheHost Host(InstallerRegistrationRead registry, InstallerRegistrationRead api, string? busy = null)
        => new(_installer, _backup, () => registry, () => api, () => busy, () => true, () => Now, RequireTrustedAcl: false);

    [Fact]
    public void Only_old_unused_top_level_packages_are_listed_and_only_offered_when_both_reads_agree()
    {
        var orphanMsi = Package("1a2b3c.msi", 30);
        var orphanMsp = Package("4d5e6f.msp", 30);
        var used = Package("7a8b9c.msi", 30);
        Package("0d1e2f.msi", 3);
        Package("notes.txt", 30);
        var nested = Package(Path.Combine("$PatchCache$", "3a4b5c.msi"), 30);

        var agreed = InstallerRegistrationRead.Complete([used]);
        var scan = InstallerPackageCleaner.Scan(Host(agreed, agreed));
        Assert.Null(scan.BlockedReason);
        Assert.Equal(new[] { orphanMsi, orphanMsp }.Order(StringComparer.OrdinalIgnoreCase),
            scan.Files.Select(f => f.Path).Order(StringComparer.OrdinalIgnoreCase));
        Assert.False(JunkFilesCleaner.InstallerOrphanCategory(Host(agreed, agreed)).IsReportOnly);

        // A package only one read knows about is never listed, and the
        // disagreement makes everything else report only.
        var apiSaysMore = InstallerRegistrationRead.Complete([used, orphanMsp]);
        var split = InstallerPackageCleaner.Scan(Host(agreed, apiSaysMore));
        Assert.Equal(new[] { orphanMsi }, split.Files.Select(f => f.Path));
        Assert.Contains("disagree", split.BlockedReason);
        var category = JunkFilesCleaner.InstallerOrphanCategory(Host(agreed, apiSaysMore));
        Assert.True(category.IsReportOnly);
        category.IsSelected = true;
        Assert.False(category.IsSelected);

        Assert.NotNull(InstallerPackageCleaner.Scan(Host(InstallerRegistrationRead.Incomplete("access denied"), agreed)).BlockedReason);
        Assert.NotNull(InstallerPackageCleaner.Scan(Host(agreed, InstallerRegistrationRead.Incomplete("error 1610"))).BlockedReason);
        Assert.NotNull(InstallerPackageCleaner.Scan(Host(agreed, agreed, busy: "An install is running.")).BlockedReason);

        Assert.True(SafetyGuard.IsWindowsInstallerPackagePath(orphanMsp, _installer));
        Assert.False(SafetyGuard.IsWindowsInstallerPackagePath(nested, _installer));
        Assert.False(SafetyGuard.IsWindowsInstallerPackagePath(Path.Combine(_installer, "notes.txt"), _installer));
    }

    [Fact]
    public void A_moved_package_waits_in_the_backup_and_a_restore_puts_it_back()
    {
        var orphan = Package("1a2b3c.msi", 30);
        var none = InstallerRegistrationRead.Complete([]);
        var host = Host(none, none);
        var files = InstallerPackageCleaner.Scan(host).Files;
        using var manifest = DeletionManifest.UseManifestPathForTests(Path.Combine(_root, "deletions.jsonl"));

        // Windows Installer got busy between the scan and the clean: nothing moves.
        var refused = Assert.Single(InstallerPackageCleaner.MoveToBackup(Host(none, none, busy: "busy"), files, dryRun: false, default));
        Assert.Equal(DeletionOutcomeKind.Skipped, refused.Outcome);
        Assert.True(File.Exists(orphan));

        var moved = Assert.Single(InstallerPackageCleaner.MoveToBackup(host, files, dryRun: false, default));
        Assert.Equal(DeletionOutcomeKind.MovedToBackup, moved.Outcome);
        Assert.True(moved.IsConfirmed);
        Assert.False(File.Exists(orphan));

        var entry = Assert.Single(DeletionManifest.LoadManifest(DateTime.UtcNow));
        Assert.Equal(orphan, entry.Path);
        Assert.True(File.Exists(entry.BackupPath));

        // A record pointing outside the backup store is refused.
        var forged = entry with { BackupPath = Path.Combine(_root, "elsewhere", "1a2b3c.msi") };
        Assert.False(InstallerPackageCleaner.TryRestore(host, forged, dryRun: false, out _));

        Assert.True(InstallerPackageCleaner.TryRestore(host, entry, dryRun: false, out var detail), detail);
        Assert.Equal("1a2b3c.msi", File.ReadAllText(orphan));
        Assert.False(File.Exists(entry.BackupPath));
    }

    [Fact]
    public void A_move_the_deletion_log_cannot_record_is_put_back()
    {
        var orphan = Package("1a2b3c.msi", 30);
        var none = InstallerRegistrationRead.Complete([]);
        var host = Host(none, none);
        var files = InstallerPackageCleaner.Scan(host).Files;
        // A file where the log's folder should be makes every append fail.
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "");
        using var manifest = DeletionManifest.UseManifestPathForTests(Path.Combine(blocker, "deletions.jsonl"));

        var result = Assert.Single(InstallerPackageCleaner.MoveToBackup(host, files, dryRun: false, TestContext.Current.CancellationToken));

        Assert.Equal(DeletionOutcomeKind.Failed, result.Outcome);
        Assert.Contains("put back", result.Reason);
        Assert.Equal("1a2b3c.msi", File.ReadAllText(orphan));
        Assert.Empty(Directory.GetFiles(_backup, "*.msi", SearchOption.AllDirectories));
    }
}
