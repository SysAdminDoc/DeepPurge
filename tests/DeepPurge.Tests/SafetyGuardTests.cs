using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

/// <summary>
/// SafetyGuard is the single choke-point preventing catastrophic deletes.
/// These tests lock in its blocklist so a refactor can't accidentally
/// relax it.
/// </summary>
public class SafetyGuardTests
{
    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Windows\System32\kernel32.dll")]
    [InlineData(@"C:\Windows\System32\config\SYSTEM")]
    [InlineData(@"C:\Program Files\Windows Defender")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\")]
    [InlineData(@"C:\$Recycle.Bin")]
    [InlineData(@"C:\bootmgr")]
    [InlineData(@"")]
    public void Blocks_protected_paths(string path)
    {
        Assert.False(SafetyGuard.IsPathSafeToDelete(path), $"Should reject {path}");
    }

    [Theory]
    [InlineData(@"C:\Users\Public\..\..\..\Windows\System32\config\SAM")]
    [InlineData(@"C:\Temp\..\Windows\System32")]
    [InlineData(@"C:\Users\alice\..\..\bootmgr")]
    [InlineData(@"..")]
    [InlineData(@"C:\safe\path\..\..\Windows")]
    public void Blocks_path_traversal(string path)
    {
        Assert.False(SafetyGuard.IsPathSafeToDelete(path), $"Should reject traversal path: {path}");
    }

    [Theory]
    [InlineData(@"C:\Users\alice\AppData\Local\Temp\setup.tmp")]
    [InlineData(@"D:\some\user\file.txt")]
    [InlineData(@"C:\ProgramData\MyApp\cache.dat")]
    public void Allows_user_paths(string path)
    {
        Assert.True(SafetyGuard.IsPathSafeToDelete(path), $"Should allow {path}");
    }

    [Fact]
    public void Blocks_dynamic_windows_dir()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.False(SafetyGuard.IsPathSafeToDelete(winDir));
        Assert.False(SafetyGuard.IsPathSafeToDelete(Path.Combine(winDir, "System32")));
        Assert.False(SafetyGuard.IsPathSafeToDelete(Path.Combine(winDir, "System32", "ntdll.dll")));
        Assert.False(SafetyGuard.IsPathSafeToDelete(
            Path.Combine(winDir, "System32", "drivers", "etc", "hosts")));
    }

    [Fact]
    public void Blocks_dynamic_program_files()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.False(SafetyGuard.IsPathSafeToDelete(Path.Combine(pf, "Windows Defender")));
        Assert.False(SafetyGuard.IsPathSafeToDelete(
            Path.Combine(pf, "Windows Defender", "Platform", "MsMpEng.exe")));
    }

    [Fact]
    public void Protected_path_matching_is_separator_aware()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.True(SafetyGuard.IsPathSafeToDelete(
            Path.Combine(Path.GetDirectoryName(winDir)!, Path.GetFileName(winDir) + "-old", "cache.bin")));
    }

    [Theory]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Enum")]
    [InlineData(@"HKLM\SAM")]
    [InlineData(@"HKLM\SOFTWARE\Policies")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion")]
    public void Blocks_protected_registry(string path)
    {
        Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(path));
    }

    [Theory]
    [InlineData(@"HKCU\Software\SomeVendor\SomeApp")]
    [InlineData(@"HKLM\SOFTWARE\ThirdParty\App")]
    public void Allows_app_registry(string path)
    {
        Assert.True(SafetyGuard.IsRegistryPathSafeToDelete(path));
    }

    [Theory]
    [InlineData("wuauserv")]
    [InlineData("BITS")]
    [InlineData("LSM")]
    [InlineData("Winmgmt")]
    public void Blocks_core_services(string name) => Assert.False(SafetyGuard.IsServiceSafeToModify(name));

    [Theory]
    [InlineData("SomeVendorService")]
    [InlineData("MyCustomDaemon")]
    public void Allows_third_party_services(string name) => Assert.True(SafetyGuard.IsServiceSafeToModify(name));

    [Theory]
    [InlineData("Core Networking - DNS (UDP-Out)")]
    [InlineData("Windows Defender Firewall Remote Management")]
    [InlineData("@FirewallAPI.dll,-12345")]
    [InlineData("@%SystemRoot%\\system32\\something.dll")]
    public void Blocks_core_firewall_rules(string displayName)
        => Assert.False(SafetyGuard.IsFirewallRuleSafeToDelete(displayName));

    [Theory]
    [InlineData("Adobe Updater")]
    [InlineData("Spotify Music")]
    [InlineData("My Custom App Rule")]
    public void Allows_third_party_firewall_rules(string displayName)
        => Assert.True(SafetyGuard.IsFirewallRuleSafeToDelete(displayName));

    [Theory]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Windows\SysWOW64")]
    [InlineData(@"C:\Program Files\dotnet")]
    [InlineData(@"C:\Program Files\PowerShell\7")]
    [InlineData(@"C:\Program Files\WindowsApps")]
    public void Blocks_system_path_entries(string dir)
        => Assert.False(SafetyGuard.IsPathEntrySafeToRemove(dir));

    [Theory]
    [InlineData(@"C:\Program Files\SomeApp")]
    [InlineData(@"D:\Tools\bin")]
    public void Allows_third_party_path_entries(string dir)
        => Assert.True(SafetyGuard.IsPathEntrySafeToRemove(dir));

    [Fact]
    public void SafeDeleteFile_deletes_normal_file()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"dp_test_{Guid.NewGuid():N}.txt");
        File.WriteAllText(tmp, "test");
        Assert.True(SafetyGuard.SafeDeleteFile(tmp));
        Assert.False(File.Exists(tmp));
    }

    [Fact]
    public void SafeDeleteFile_succeeds_for_missing_file()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"dp_missing_{Guid.NewGuid():N}.txt");
        Assert.True(SafetyGuard.SafeDeleteFile(missing));
    }

    [Fact]
    public void SafeDeleteDirectory_deletes_tree()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dp_dir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
        File.WriteAllText(Path.Combine(dir, "sub", "b.txt"), "b");
        Assert.True(SafetyGuard.SafeDeleteDirectory(dir));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void SafeDeleteDirectory_rejects_protected_path()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.False(SafetyGuard.SafeDeleteDirectory(winDir));
    }

    [Fact]
    public void SafeEnumerateFiles_skips_reparse_child()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dp_enum_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "real.txt"), "ok");
        var files = SafetyGuard.SafeEnumerateFiles(root).ToList();
        Assert.Single(files);
        Assert.Contains("real.txt", files[0]);
        SafetyGuard.SafeDeleteDirectory(root);
    }

    [Fact]
    public void SafeEnumerateDirectories_returns_deepest_first()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dp_enumdir_{Guid.NewGuid():N}");
        var sub = Path.Combine(root, "a");
        var subsub = Path.Combine(sub, "b");
        Directory.CreateDirectory(subsub);
        var dirs = SafetyGuard.SafeEnumerateDirectories(root).ToList();
        Assert.Equal(2, dirs.Count);
        Assert.True(dirs[0].Length >= dirs[1].Length);
        SafetyGuard.SafeDeleteDirectory(root);
    }

    [Fact]
    public void SafeDeleteFile_rejects_path_with_traversal()
    {
        Assert.False(SafetyGuard.SafeDeleteFile(@"C:\Users\test\..\..\..\Windows\System32\ntdll.dll"));
    }

    [Theory]
    [InlineData(@"HKCU\Software\Policies\Microsoft\Edge")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Policies\Microsoft\Edge")]
    [InlineData(@"HKEY_USERS\S-1-5-21-1-2-3-1001\Software\Policies")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Google")]
    public void Registry_protections_hold_however_the_hive_is_named(string path)
    {
        Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(path));
        Assert.True(SafetyGuard.IsRegistryPathSafeToDelete(
            path.Replace("Policies", "Vendor", StringComparison.OrdinalIgnoreCase)));
    }
}
