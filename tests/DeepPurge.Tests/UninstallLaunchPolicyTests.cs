using System.Diagnostics;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Models;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public sealed class UninstallLaunchPolicyTests
{
    private const string Desktop = "S-1-5-21-1-2-3-1001";
    private const string OtherAdmin = "S-1-5-21-1-2-3-1002";

    [Fact]
    public void Per_user_entries_run_as_their_owner_or_not_at_all()
    {
        var machine = new InstalledProgram
        {
            RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App",
            Source = RegistrySource.HKLM_Uninstall,
        };
        var mine = new InstalledProgram
        {
            RegistryPath = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App",
            Source = RegistrySource.HKCU_Uninstall,
            OwnerSid = Desktop,
        };
        var someoneElse = new InstalledProgram
        {
            RegistryPath = $@"HKU\{OtherAdmin}\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App",
            Source = RegistrySource.HKCU_Uninstall,
            OwnerSid = OtherAdmin,
        };

        // Elevated (normal UAC: this process runs as the desktop user's admin token).
        Assert.Equal(UninstallLaunchRoute.CurrentProcess,
            UninstallLaunchPolicy.Choose(machine, Desktop, Desktop, Desktop, elevated: true).Route);
        Assert.Equal(UninstallLaunchRoute.OriginalUser,
            UninstallLaunchPolicy.Choose(mine, Desktop, Desktop, Desktop, elevated: true).Route);
        var refused = UninstallLaunchPolicy.Choose(someoneElse, Desktop, Desktop, Desktop, elevated: true);
        Assert.Equal(UninstallLaunchRoute.Refused, refused.Route);
        Assert.Contains("another account", refused.Reason);

        // Elevated as a different admin: that admin's HKCU entries have no desktop token.
        var adminHkcu = new InstalledProgram
        {
            RegistryPath = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App",
            Source = RegistrySource.HKCU_Uninstall,
        };
        Assert.Equal(UninstallLaunchRoute.Refused,
            UninstallLaunchPolicy.Choose(adminHkcu, OtherAdmin, Desktop, OtherAdmin, elevated: true).Route);

        // Not elevated: the user's own entries run as is; nothing runs for another account.
        Assert.Equal(UninstallLaunchRoute.CurrentProcess,
            UninstallLaunchPolicy.Choose(mine, Desktop, Desktop, Desktop, elevated: false).Route);
        Assert.Equal(UninstallLaunchRoute.Refused,
            UninstallLaunchPolicy.Choose(someoneElse, Desktop, Desktop, Desktop, elevated: false).Route);

        var psi = new ProcessStartInfo(@"C:\Users\me\AppData\Local\App\unins000.exe", @"/SILENT /LOG=""C:\x y\log.txt""")
        {
            CreateNoWindow = true,
        };
        var command = UninstallLaunchPolicy.ToOriginalUserCommand(psi);
        Assert.Equal(ExternalProcessExecutionContext.OriginalInteractiveUser, command.ExecutionContext);
        Assert.Equal(
            @"C:\Users\me\AppData\Local\App\unins000.exe /SILENT /LOG=""C:\x y\log.txt""",
            OriginalUserProcessLauncher.BuildCommandLine(command));
    }

    [Fact]
    public void Other_user_entries_carry_their_sid_once()
    {
        var (openPath, basePath, hivePrefix) = InstalledProgramScanner.UserHiveUninstallLocation(OtherAdmin);
        var registryPath = InstalledProgramScanner.BuildRegistryPath(hivePrefix, basePath, "App");

        Assert.StartsWith(OtherAdmin + @"\", openPath);
        Assert.Equal($@"HKU\{OtherAdmin}\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App", registryPath);
        Assert.Single(registryPath.Split('\\'), part => part == OtherAdmin);
    }

    [Fact]
    public void Uninstallers_that_would_delete_a_shared_folder_are_refused()
    {
        var suite = new InstalledProgram
        {
            DisplayName = "Suite",
            RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Suite",
            InstallLocation = @"D:\Apps\Suite",
        };
        var editor = new InstalledProgram
        {
            DisplayName = "Editor",
            RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Editor",
            InstallLocation = @"D:\Apps\Suite\Editor\",
        };
        var atRoot = new InstalledProgram
        {
            DisplayName = "Rooted",
            RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Rooted",
            InstallLocation = "\"C:\"",
        };
        var inventory = new[] { suite, editor, atRoot };

        Assert.Contains("Editor", UninstallLaunchPolicy.InstallFolderRefusal(suite, inventory));
        Assert.Contains(@"drive root C:\", UninstallLaunchPolicy.InstallFolderRefusal(atRoot, inventory));
        Assert.Equal(string.Empty, UninstallLaunchPolicy.InstallFolderRefusal(editor, inventory));
        Assert.Equal(string.Empty, UninstallLaunchPolicy.InstallFolderRefusal(
            new InstalledProgram { DisplayName = "Msi", InstallLocation = @"C:\", IsWindowsInstaller = true },
            inventory));
    }

    [Fact]
    public void Broken_entries_are_flagged_and_forced_uninstall_gets_only_their_own_folder()
    {
        var broken = new InstalledProgram
        {
            DisplayName = "Gone",
            RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Gone",
            InstallLocation = @"D:\Apps\Gone",
            UninstallString = $"\"D:\\Apps\\Gone\\missing-{Guid.NewGuid():N}\\unins000.exe\"",
        };
        RemovalCapabilityInspector.Populate(broken);
        Assert.True(broken.UninstallerMissing);

        var suite = new InstalledProgram { DisplayName = "Suite", InstallLocation = @"D:\Apps\Suite", IsWindowsInstaller = true };
        var editor = new InstalledProgram { DisplayName = "Editor", InstallLocation = @"D:\Apps\Suite\Editor" };
        var inventory = new[] { broken, suite, editor };

        Assert.Equal(@"D:\Apps\Gone", UninstallEngine.ForcedScanFolder(broken, inventory, out var none));
        Assert.Equal(string.Empty, none);
        // Windows Installer entries get the guard too: the forced scan treats the whole folder as theirs.
        Assert.Equal(string.Empty, UninstallEngine.ForcedScanFolder(suite, inventory, out var why));
        Assert.Contains("Editor", why);
    }
}
