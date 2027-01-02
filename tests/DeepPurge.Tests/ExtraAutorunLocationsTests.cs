using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Startup;
using Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

public sealed class ExtraAutorunLocationsTests
{
    [Fact]
    public void Each_extra_location_is_read_from_a_fake_hive_and_stays_read_only()
    {
        var rootPath = $@"Software\DeepPurgeTests\autoruns-{Guid.NewGuid():N}";
        try
        {
            using (var root = Registry.CurrentUser.CreateSubKey(rootPath))
            {
                using (var ifeo = root.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\sethc.exe"))
                    ifeo.SetValue("Debugger", @"C:\Tools\cmd-hijack.exe");
                using (var quiet = root.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\notepad.exe"))
                    quiet.SetValue("GlobalFlag", 0);
                using (var winlogon = root.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"))
                {
                    winlogon.SetValue("Shell", @"explorer.exe,C:\Tools\shell-extra.exe");
                    winlogon.SetValue("Userinit", @"C:\Windows\system32\userinit.exe,");
                }
                using (var windows = root.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows"))
                {
                    windows.SetValue("AppInit_DLLs", @"C:\Tools\inject.dll");
                    windows.SetValue("LoadAppInit_DLLs", 0, RegistryValueKind.DWord);
                }
                using (var setup = root.CreateSubKey(@"SOFTWARE\Microsoft\Active Setup\Installed Components\{11111111-2222-3333-4444-555555555555}"))
                {
                    setup.SetValue("", "Contoso Setup");
                    setup.SetValue("StubPath", @"C:\Tools\stub.exe /user");
                }
                using (var session = root.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
                    session.SetValue("BootExecute", new[] { "autocheck autochk *", @"C:\Tools\boot.exe" }, RegistryValueKind.MultiString);
            }

            var failures = new List<ScanIssue>();
            List<AutorunEntry> entries;
            using (var root = Registry.CurrentUser.OpenSubKey(rootPath)!)
                entries = ExtraAutorunLocations.ReadRegistry(root, "HKLM", failures);

            Assert.Empty(failures);
            var hijack = Assert.Single(entries, e => e.Type == AutorunType.ImageHijack);
            Assert.Equal("sethc.exe", hijack.Name);
            Assert.EndsWith(@"Image File Execution Options\sethc.exe", hijack.RegistryPath);
            Assert.Equal(new[] { "explorer.exe", @"C:\Tools\shell-extra.exe", @"C:\Windows\system32\userinit.exe" },
                entries.Where(e => e.Type == AutorunType.Winlogon).Select(e => e.Command));
            var appInit = Assert.Single(entries, e => e.Type == AutorunType.AppInitDll);
            Assert.False(appInit.IsEnabled);
            Assert.Equal("Contoso Setup", Assert.Single(entries, e => e.Type == AutorunType.ActiveSetup).Name);
            Assert.Equal(2, entries.Count(e => e.Type == AutorunType.BootExecute));
            Assert.All(entries, e => Assert.False(e.MutationSupported));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(rootPath, throwOnMissingSubKey: false);
        }
    }
}
