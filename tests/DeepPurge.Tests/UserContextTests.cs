using DeepPurge.Core.App;
using DeepPurge.Core.Cleaning;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Shell;
using DeepPurge.Core.Shortcuts;
using Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

/// <summary>
/// Administrator Protection runs DeepPurge as a separate admin account, so
/// per-user work has to follow the person at the desktop instead of the
/// process. A fake desktop user with its own profile folder and hive stands
/// in for that here.
/// </summary>
public sealed class UserContextTests
{
    private const string FakeSid = "S-1-5-21-1000000001-1000000002-1000000003-1001";

    [Fact]
    public void Per_user_scans_and_deletions_follow_the_desktop_user_not_the_process()
    {
        var id = Guid.NewGuid().ToString("N");
        var profile = Path.Combine(AppContext.BaseDirectory, "user-context-tests", id, "Profile");
        var hivePath = $@"Software\DeepPurge-Tests\{id}";
        var orphanPathEntry = $@"C:\DeepPurge-UserContextTests-{id}\bin";
        using var hive = Registry.CurrentUser.CreateSubKey(hivePath, writable: true);
        try
        {
            Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local", "Temp"));
            using (var folders = hive.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
            {
                folders.SetValue("Desktop", @"%USERPROFILE%\Redirected Desktop", RegistryValueKind.ExpandString);
                folders.SetValue("Local AppData", @"%USERPROFILE%\AppData\Local", RegistryValueKind.ExpandString);
            }
            using (var env = hive.CreateSubKey("Environment"))
            {
                env.SetValue("TEMP", @"%USERPROFILE%\AppData\Local\Temp", RegistryValueKind.ExpandString);
                env.SetValue("Path", orphanPathEntry, RegistryValueKind.ExpandString);
            }

            var desktopUser = new UserContext(FakeSid, profile, () => hive, isProcessUser: false);
            using var scope = UserContext.Use(desktopUser);
            var localAppData = Path.Combine(profile, "AppData", "Local");
            var temp = Path.Combine(localAppData, "Temp");

            Assert.Equal(Path.Combine(profile, "Redirected Desktop"), UserContext.Current.Desktop);
            Assert.Equal(localAppData, UserContext.Current.LocalAppData);
            Assert.Equal(temp, UserContext.Current.Temp);
            Assert.Equal(Path.Combine(localAppData, "Foo"), UserContext.Current.ExpandVariables(@"%LOCALAPPDATA%\Foo"));

            // Junk cleaning: the desktop user's Temp counts, the elevated account's doesn't.
            Assert.True(SafetyGuard.IsJunkPathSafeToDelete(Path.Combine(temp, "junk.tmp")));
            Assert.False(SafetyGuard.IsJunkPathSafeToDelete(Path.Combine(Path.GetTempPath(), "junk.tmp")));

            // Scanners read the desktop user's folders and hive.
            Assert.Contains(Path.Combine(profile, "Redirected Desktop"), ShortcutRepairScanner.EnumerateRoots());
            Assert.Contains(PathCleaner.ScanPathEntries(), e => e.Directory == orphanPathEntry && e.Source == "User");
            Assert.True(Winapp2Paths.TryExpand(@"%LocalAppData%\Vendor", out var expanded, out _));
            Assert.Equal(Path.Combine(localAppData, "Vendor"), expanded);

            // Deletions of an HKCU path land in the same hive, through HKU.
            Assert.True(RegistryDeletion.TryParseKeyPath(@"HKCU\Software\Vendor", out var target));
            Assert.Equal(RegistryHive.Users, target.Hive);
            Assert.Equal($@"{FakeSid}\Software\Vendor", target.SubKey);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(hivePath, throwOnMissingSubKey: false);
            try { Directory.Delete(Path.GetDirectoryName(profile)!, recursive: true); }
            catch { /* best-effort test cleanup */ }
        }
    }
}
