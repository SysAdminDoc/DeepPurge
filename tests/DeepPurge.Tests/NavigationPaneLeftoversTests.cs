using DeepPurge.Core.Models;
using DeepPurge.Core.Registry;
using Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

public sealed class NavigationPaneLeftoversTests
{
    [Fact]
    public void Only_the_removed_clients_own_navigation_entry_and_sync_root_are_leftovers()
    {
        var rootPath = $@"Software\DeepPurgeTests\navpane-{Guid.NewGuid():N}";
        var prefix = $@"HKCU\{rootPath}";
        const string folder = @"D:\DeepPurgeTestApps\Cloud";
        const string nameSpace = @"UserSoftware\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace";
        var ours = "{11111111-0000-0000-0000-000000000001}";
        var other = "{11111111-0000-0000-0000-000000000002}";
        var offline = "{11111111-0000-0000-0000-000000000003}";
        try
        {
            using (var root = Registry.CurrentUser.CreateSubKey(rootPath))
            {
                void Clsid(string id, string icon, string target)
                {
                    using (root.CreateSubKey($@"{nameSpace}\{id}")) { }
                    using (var k = root.CreateSubKey($@"UserClasses\CLSID\{id}\DefaultIcon")) k.SetValue("", icon);
                    using (var k = root.CreateSubKey($@"UserClasses\CLSID\{id}\Instance\InitPropertyBag")) k.SetValue("TargetFolderPath", target);
                }
                Clsid(ours, @"D:\DeepPurgeTestApps\Cloud\cloud.exe,0", @"C:\Users\pat\CloudFiles");
                // Another client whose folder is missing, and ours on a drive that isn't plugged in.
                Clsid(other, @"C:\Other\other.exe,0", @"C:\Missing\folder");
                Clsid(offline, @"D:\DeepPurgeTestApps\Cloud\cloud.exe,0", @"Q:\Cloud");

                const string syncRoots = @"MachineSoftware\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";
                using (var k = root.CreateSubKey($@"{syncRoots}\CloudCo!S-1-5-21-1!Personal")) k.SetValue("IconResource", @"D:\DeepPurgeTestApps\Cloud\cloud.exe,-1");
                using (root.CreateSubKey($@"{syncRoots}\Dropbox!S-1-5-21-1!Personal")) { }
            }

            List<LeftoverItem> found;
            using (var root = Registry.CurrentUser.OpenSubKey(rootPath)!)
            using (var hives = new AssociationHives(
                       root.OpenSubKey("UserSoftware"), $@"{prefix}\UserSoftware",
                       root.OpenSubKey("UserClasses"), $@"{prefix}\UserClasses",
                       root.OpenSubKey("MachineSoftware"), $@"{prefix}\MachineSoftware",
                       root.OpenSubKey("MachineClasses"), $@"{prefix}\MachineClasses"))
                found = NavigationPaneLeftovers.Scan(hives, folder, "Box Cloud", path => !path.StartsWith("Q:", StringComparison.OrdinalIgnoreCase));

            var paths = found.Select(f => f.Path.Replace(prefix + "\\", "")).ToList();
            Assert.Contains($@"{nameSpace}\{ours}", paths);
            Assert.Contains($@"UserClasses\CLSID\{ours}", paths);
            Assert.Contains(paths, p => p.EndsWith(@"SyncRootManager\CloudCo!S-1-5-21-1!Personal", StringComparison.Ordinal));
            Assert.DoesNotContain(paths, p => p.Contains(other) || p.Contains(offline) || p.Contains("Dropbox"));
            Assert.All(found, f => Assert.False(f.IsSelected));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(rootPath, throwOnMissingSubKey: false);
        }
    }
}
