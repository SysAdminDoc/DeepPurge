using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Privacy;
using DeepPurge.Core.Safety;
using Microsoft.Win32;

namespace DeepPurge.Tests;

public sealed class ExplorerHistoryTests
{
    [Fact]
    public void History_keys_are_sized_from_their_data_backed_up_and_deleted_in_the_desktop_users_hive()
    {
        var id = Guid.NewGuid().ToString("N");
        var root = $@"Software\DeepPurgeTests\{id}";
        var typed = $@"{root}\TypedPaths";
        var search = $@"{root}\WordWheelQuery";
        var missing = $@"{root}\RunMRU";
        var backupRoot = Path.Combine(Path.GetTempPath(), "DeepPurgeTests", id);
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(typed))
                key.SetValue("url1", @"C:\Projects");
            using (var key = Registry.CurrentUser.CreateSubKey(search))
                key.SetValue("0", new byte[] { 1, 2, 3, 4, 5, 6 }, RegistryValueKind.Binary);

            // A desktop user whose hive is elsewhere: the scan reads that hive, not the process's.
            using (var fakeHive = Registry.CurrentUser.OpenSubKey(root)!)
            {
                var desktopUser = new UserContext("S-1-5-21-1-2-3-1001", Path.GetTempPath(), () => fakeHive, isProcessUser: false);
                var viaDesktop = EvidenceRemover.ScanExplorerHistory(desktopUser, new[] { "TypedPaths" });
                Assert.Equal(@"HKCU\TypedPaths", Assert.Single(viaDesktop.Items).Path);
            }

            var cat = EvidenceRemover.ScanExplorerHistory(UserContext.Current, new[] { typed, search, missing });
            Assert.Equal(2, cat.Items.Count);
            Assert.All(cat.Items, item => Assert.True(item.IsRegistryKey));
            // "url1" (4 chars) + "C:\Projects" (11 chars + terminator), in UTF-16; "0" + 6 bytes.
            Assert.Equal(4 * 2 + 12 * 2, cat.Items[0].SizeBytes);
            Assert.Equal(1 * 2 + 6, cat.Items[1].SizeBytes);

            var store = new RegistryBackupStore(backupRoot, requireTrustedAcl: false);
            using var manifest = DeletionManifest.UseManifestPathForTests(Path.Combine(backupRoot, "deletions-test.jsonl"));

            var preview = EvidenceRemover.CleanTracesSafe(new[] { cat }, new DeleteOptions(DryRun: true), null, default, store);
            Assert.Equal(2, preview.ItemsPreviewed);
            Assert.NotNull(Registry.CurrentUser.OpenSubKey(typed));

            var clean = EvidenceRemover.CleanTracesSafe(new[] { cat }, DeleteOptions.Default, null, default, store);
            Assert.Equal(2, clean.ItemsConfirmed);
            Assert.Equal(cat.TotalSize, clean.BytesConfirmed);
            Assert.Null(Registry.CurrentUser.OpenSubKey(typed));
            Assert.Null(Registry.CurrentUser.OpenSubKey(search));
            Assert.Equal(2, Directory.GetFiles(backupRoot, "*.reg", SearchOption.AllDirectories).Length);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
            if (Directory.Exists(backupRoot)) Directory.Delete(backupRoot, recursive: true);
        }
    }
}
