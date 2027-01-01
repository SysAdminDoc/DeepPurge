using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.FileSystem;
using DeepPurge.Core.Models;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Safety;
using global::Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

/// <summary>
/// One delete-or-skip decision per class that removes or lists things for
/// removal and had no test of its own.
/// </summary>
public class DestructiveClassTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "deeppurge-destructive-tests-" + Guid.NewGuid().ToString("N"));

    public DestructiveClassTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void EmptyFolderScanner_lists_truly_empty_folders_only()
    {
        var scanned = Path.Combine(_root, "scan");
        var empty = Directory.CreateDirectory(Path.Combine(scanned, "empty")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(scanned, "nested")).FullName;
        var inner = Directory.CreateDirectory(Path.Combine(nested, "inner")).FullName;
        var hiddenOnly = Directory.CreateDirectory(Path.Combine(scanned, "hidden-only")).FullName;
        var hiddenFile = Path.Combine(hiddenOnly, "desktop.ini");
        File.WriteAllText(hiddenFile, "[.ShellClassInfo]");
        File.SetAttributes(hiddenFile, FileAttributes.Hidden | FileAttributes.System);
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside-empty")).FullName;
        TestJunction.Create(Path.Combine(scanned, "link"), outside);

        var found = EmptyFolderScanner.ScanForEmptyFolders(scanned).Select(f => f.Path).ToList();

        Assert.Equal(new[] { empty, nested, inner }.Order(StringComparer.OrdinalIgnoreCase), found.Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void EmptyFolderScanner_skips_a_folder_that_gained_a_file_after_the_scan()
    {
        var scanned = Path.Combine(_root, "scan");
        var gained = Directory.CreateDirectory(Path.Combine(scanned, "gained")).FullName;
        var stillEmpty = Directory.CreateDirectory(Path.Combine(scanned, "still-empty")).FullName;
        var folders = EmptyFolderScanner.ScanForEmptyFolders(scanned);
        foreach (var folder in folders) folder.IsSelected = true;
        File.WriteAllText(Path.Combine(gained, "new.txt"), "arrived after the scan");

        var summary = EmptyFolderScanner.DeleteEmptyFolders(folders, new DeleteOptions(UseRecycleBin: false));

        Assert.Equal(1, summary.ItemsDeleted);
        Assert.Contains(summary.SkippedReasons, r => r.Contains("no longer empty"));
        Assert.True(Directory.Exists(gained));
        Assert.False(Directory.Exists(stillEmpty));
    }

    [Theory]
    [InlineData("Microsoft.WindowsCalculator_11.2405.2.0_x64__8wekyb3d8bbwe", false, true)]
    [InlineData("Microsoft.WindowsStore_22405.1401.0.0_x64__8wekyb3d8bbwe", true, false)]
    [InlineData("Vendor.App_1.0.0.0_x64__abc'; Remove-Item C:\\ -Recurse; '", false, false)]
    [InlineData("", false, false)]
    public async Task WindowsAppManager_refuses_protected_or_malformed_packages(string fullName, bool nonRemovable, bool expected)
    {
        var app = new WindowsApp { PackageFullName = fullName, IsNonRemovable = nonRemovable };

        Assert.Equal(expected, await WindowsAppManager.RemoveAppAsync(app, dryRun: true));
    }

    [Fact]
    public void LockedFileResolver_names_the_process_holding_a_file()
    {
        var path = Path.Combine(_root, "held.bin");
        using (var held = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var lockers = LockedFileResolver.GetLockingProcesses(path);
            Assert.Contains(lockers, p => p.ProcessId == Environment.ProcessId);
        }

        Assert.DoesNotContain(LockedFileResolver.GetLockingProcesses(path), p => p.ProcessId == Environment.ProcessId);
    }

    [Fact]
    public void ScanDiagnosticsLedger_records_a_scan_as_one_line()
    {
        var ledger = Path.Combine(_root, "scan-diagnostics.jsonl");
        ScanDiagnosticsLedger.UsePathForTests(ledger);
        try
        {
            ScanDiagnosticsLedger.Record(
                "destructive-test-scan",
                ScanResult<int>.Complete("destructive-test-scan", new[] { 1, 2, 3 }, TimeSpan.FromMilliseconds(12)));

            var line = Assert.Single(File.ReadAllLines(ledger));
            Assert.Contains("\"destructive-test-scan\"", line);
        }
        finally
        {
            ScanDiagnosticsLedger.UsePathForTests(null!);
        }
    }

    [Fact]
    public void RegistryHunter_finds_a_planted_value_and_ignores_short_needles()
    {
        var marker = "dphunt" + Guid.NewGuid().ToString("N");
        var subKey = $@"Software\DeepPurgeTests\{marker}";
        using (var key = Registry.CurrentUser.CreateSubKey(subKey))
            key.SetValue("InstallLocation", $@"C:\Apps\{marker}");
        try
        {
            Assert.Empty(RegistryHunter.Search("ab"));

            var hits = RegistryHunter.Search(
                marker,
                new RegistryHuntOptions(Scope: RegistrySearchScope.Keys, MaxHits: 5, Timeout: TimeSpan.FromSeconds(20)),
                progress: null);

            Assert.Contains(hits, h => h.Path.EndsWith(marker, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void AmcacheParser_calls_an_entry_a_remnant_only_when_it_is_uninstalled_and_still_on_disk()
    {
        var onDisk = Directory.CreateDirectory(Path.Combine(_root, "OldTool")).FullName;
        var entries = new[]
        {
            new AmcacheEntry("OldTool", "", onDisk, "", DateTime.MinValue),
            new AmcacheEntry("Editor", "", onDisk, "", DateTime.MinValue),
            new AmcacheEntry("GoneTool", "", Path.Combine(_root, "missing"), "", DateTime.MinValue),
            new AmcacheEntry("NoPath", "", "", "", DateTime.MinValue),
        };
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Editor Suite 2026" };

        var remnants = AmcacheParser.FilterRemnants(entries, installed);

        Assert.Equal(new[] { "OldTool" }, remnants.Select(r => r.Name));
    }
}
