using DeepPurge.Core.Models;
using DeepPurge.Core.Registry;
using Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

public sealed class FileAssociationLeftoversTests
{
    [Fact]
    public void A_removed_tools_associations_are_found_in_the_hive_they_live_in()
    {
        var rootPath = $@"Software\DeepPurgeTests\assoc-{Guid.NewGuid():N}";
        var prefix = $@"HKCU\{rootPath}";
        const string folder = @"D:\DeepPurgeTestApps\Tool";
        const string toolCommand = "\"D:\\DeepPurgeTestApps\\Tool\\tool.exe\" \"%1\"";
        try
        {
            using (var root = Registry.CurrentUser.CreateSubKey(rootPath))
            {
                using (var k = root.CreateSubKey(@"UserClasses\Applications\tool.exe\shell\open\command")) k.SetValue("", toolCommand);
                using (var k = root.CreateSubKey(@"UserClasses\Applications\other.exe\shell\open\command")) k.SetValue("", @"C:\Other\other.exe ""%1""");
                using (var k = root.CreateSubKey(@"UserClasses\Tool.Document\shell\open\command")) k.SetValue("", toolCommand);
                using (var k = root.CreateSubKey(@"UserClasses\.tooldoc\OpenWithProgids")) k.SetValue("Tool.Document", Array.Empty<byte>(), RegistryValueKind.None);

                const string fileExts = @"UserSoftware\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.tooldoc";
                using (var k = root.CreateSubKey($@"{fileExts}\OpenWithList"))
                {
                    k.SetValue("a", "tool.exe");
                    k.SetValue("b", "other.exe");
                    k.SetValue("MRUList", "ab");
                }
                using (var k = root.CreateSubKey($@"{fileExts}\OpenWithProgids")) k.SetValue("Tool.Document", Array.Empty<byte>(), RegistryValueKind.None);
                using (var k = root.CreateSubKey(@"UserSoftware\RegisteredApplications")) k.SetValue("Tool", @"Software\Tool\Capabilities");
                using (var k = root.CreateSubKey(@"UserSoftware\Tool\Capabilities")) k.SetValue("ApplicationIcon", @"D:\DeepPurgeTestApps\Tool\tool.exe,0");

                // Same ProgID in both classes roots: the user's copy is the
                // removed tool's, the machine's belongs to a working program.
                using (var k = root.CreateSubKey(@"UserClasses\Shared.File\shell\open\command")) k.SetValue("", toolCommand);
                using (var k = root.CreateSubKey(@"MachineClasses\Shared.File\shell\open\command")) k.SetValue("", @"C:\Working\app.exe ""%1""");
                using (var k = root.CreateSubKey(@"MachineClasses\.shared")) k.SetValue("", "Shared.File");
                using (var k = root.CreateSubKey(@"MachineClasses\.shared\OpenWithProgids")) k.SetValue("Shared.File", Array.Empty<byte>(), RegistryValueKind.None);
            }

            List<LeftoverItem> found;
            using (var root = Registry.CurrentUser.OpenSubKey(rootPath)!)
            using (var hives = new AssociationHives(
                       root.OpenSubKey("UserSoftware"), $@"{prefix}\UserSoftware",
                       root.OpenSubKey("UserClasses"), $@"{prefix}\UserClasses",
                       root.OpenSubKey("MachineSoftware"), $@"{prefix}\MachineSoftware",
                       root.OpenSubKey("MachineClasses"), $@"{prefix}\MachineClasses"))
                found = FileAssociationLeftovers.Scan(hives, folder);

            var paths = found.Select(f => f.Path.Replace(prefix + "\\", "")).ToList();
            var fileExtsPath = @"UserSoftware\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.tooldoc";
            Assert.Contains(@"UserClasses\Applications\tool.exe", paths);
            Assert.Contains(@"UserClasses\Tool.Document", paths);
            Assert.Contains(@"UserClasses\.tooldoc\OpenWithProgids\Tool.Document", paths);
            Assert.Contains($@"{fileExtsPath}\OpenWithList\a", paths);
            Assert.Contains($@"{fileExtsPath}\OpenWithProgids\Tool.Document", paths);
            Assert.Contains(@"UserSoftware\RegisteredApplications\Tool", paths);
            Assert.Contains(@"UserClasses\Shared.File", paths);

            // Nothing from the other program or the machine's working copy.
            Assert.DoesNotContain($@"{fileExtsPath}\OpenWithList\b", paths);
            Assert.DoesNotContain(paths, p => p.StartsWith("MachineClasses", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(paths, p => p.Contains("other.exe", StringComparison.OrdinalIgnoreCase));

            var openWith = Assert.Single(found, f => f.Path.EndsWith(@"OpenWithList\a", StringComparison.Ordinal));
            Assert.Equal(LeftoverType.RegistryValue, openWith.Type);
            Assert.Equal("a", openWith.RegistryValueName);
            Assert.All(found, f => Assert.False(f.IsSelected));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(rootPath, throwOnMissingSubKey: false);
        }
    }
}
