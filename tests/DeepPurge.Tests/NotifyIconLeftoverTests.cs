using DeepPurge.Core.Registry;
using DeepPurge.Core.Shortcuts;
using Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

public sealed class NotifyIconLeftoverTests
{
    [Fact]
    public void A_removed_programs_tray_icon_settings_are_a_leftover_and_dead_pins_are_listed_only()
    {
        var rootPath = $@"Software\DeepPurgeTests\tray-{Guid.NewGuid():N}";
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var folder = Path.Combine(programFiles, "DeepPurgeTestVendor", "Tool");
        try
        {
            using (var root = Registry.CurrentUser.CreateSubKey(rootPath))
            {
                // {6D809377-...} is Program Files (x64), the form Windows writes.
                using (var k = root.CreateSubKey("1111")) k.SetValue("ExecutablePath", @"{6D809377-6AF0-444B-8957-A3773F02200E}\DeepPurgeTestVendor\Tool\tool.exe");
                using (var k = root.CreateSubKey("2222")) k.SetValue("ExecutablePath", @"C:\Other\other.exe");
                using (var k = root.CreateSubKey("3333")) k.SetValue("ExecutablePath", Path.Combine(programFiles, "DeepPurgeTestVendor", "ToolBox", "box.exe"));
            }

            List<Core.Models.LeftoverItem> found;
            using (var root = Registry.CurrentUser.OpenSubKey(rootPath))
                found = RegistryLeftoverScanner.NotifyIconLeftovers(root, $@"HKCU\{rootPath}", folder);

            var hit = Assert.Single(found);
            Assert.Equal($@"HKCU\{rootPath}\1111", hit.Path);
            Assert.False(hit.IsSelected);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(rootPath, throwOnMissingSubKey: false);
        }

        var pin = new ShortcutEntry { Path = @"C:\pins\gone.lnk", Status = ShortcutStatus.Broken, IsTaskbarPin = true };
        Assert.Contains("Unpin", pin.Note);
        Assert.Equal(0, new ShortcutRepairScanner().RecycleBroken(new[] { pin }, dryRun: true));
    }
}
