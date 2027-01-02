using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Security;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public sealed class UninstallGuardTests
{
    [Fact]
    public void Registered_security_products_match_by_exe_folder_or_name()
    {
        var products = new[]
        {
            new SecurityProduct("Norton 360", @"%ProgramFiles%\Norton\Suite\NortonUI.exe"),
            new SecurityProduct("Windows Defender", "windowsdefender://"),
        };
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        Assert.NotNull(SecurityProductCatalog.Match("NortonLifeLock Suite", Path.Combine(programFiles, "Norton"), products));
        Assert.NotNull(SecurityProductCatalog.Match("Norton", null, products));
        Assert.NotNull(SecurityProductCatalog.Match("Norton 360", "", products));
        Assert.Null(SecurityProductCatalog.Match("Nortonville Maps", Path.Combine(programFiles, "Nortonville"), products));
        Assert.Null(SecurityProductCatalog.Match("7-Zip", Path.Combine(programFiles, "7-Zip"), products));

        var root = Path.Combine(Path.GetTempPath(), $"DeepPurge_Security_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var executable = Path.Combine(root, "uninstall.exe");
            File.WriteAllBytes(executable, new byte[] { 0x4D, 0x5A });
            var program = new InstalledProgram
            {
                DisplayName = "Norton 360",
                RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Norton",
                UninstallString = $"\"{executable}\"",
                Source = RegistrySource.HKLM_Uninstall,
            };
            RemovalCapabilityInspector.Populate(program);
            program.IsSecurityProduct = true;

            Assert.True(program.RemovalSupported);
            Assert.Equal(SecurityProductCatalog.Reason, program.RemovalStatus);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_running_program_is_named_and_a_batch_lists_it_as_skipped()
    {
        var program = new InstalledProgram { DisplayName = "Editor", InstallLocation = @"D:\Apps\Editor\" };
        var snapshot = new[]
        {
            new RunningProcessInfo(10, @"D:\Apps\Editor\editor.exe", "Editor", "Contoso"),
            new RunningProcessInfo(11, @"D:\Apps\Editor\helpers\crash.exe", "", ""),
            new RunningProcessInfo(12, @"D:\Apps\EditorPlus\plus.exe", "", ""),
        };

        var busy = RunningProgramGuard.ProcessesOf(program, snapshot);

        Assert.Equal(new[] { 10, 11 }, busy.Select(p => p.ProcessId));
        Assert.Equal("editor.exe, crash.exe", RunningProgramGuard.Describe(busy));
        Assert.Empty(RunningProgramGuard.ProcessesOf(new InstalledProgram { InstallLocation = @"D:\" }, snapshot));

        var other = new InstalledProgram { DisplayName = "Viewer" };
        var note = BulkUninstallSelection.SkippedNote(
            new[] { program, other },
            new[]
            {
                new UninstallResult { Success = false, Outcome = UninstallOutcome.Skipped, UninstallerSkipped = true, ErrorOutput = RunningProgramGuard.BatchSkipReason(busy) },
                new UninstallResult { Success = true, Outcome = UninstallOutcome.Completed },
            });
        Assert.StartsWith(" Skipped Editor (It's running (editor.exe, crash.exe)", note);
        Assert.DoesNotContain("Viewer", note);
    }

    [Fact]
    public void Owners_come_from_a_programs_own_folder_never_a_shared_one()
    {
        var editor = new InstalledProgram { DisplayName = "Contoso Editor", InstallLocation = @"D:\Contoso\Editor", RegistryPath = "A" };
        var viewer = new InstalledProgram { DisplayName = "Contoso Viewer", InstallLocation = @"D:\Contoso\Viewer", RegistryPath = "B" };
        var suite = new InstalledProgram { DisplayName = "Contoso Suite", InstallLocation = @"D:\Contoso", RegistryPath = "C" };
        var common = new InstalledProgram
        {
            DisplayName = "Shared Runtime",
            InstallLocation = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "Shared Runtime"),
            RegistryPath = "D",
        };
        var matcher = new ProgramOwnerMatcher(new[] { editor, viewer, suite, common }, @"C:\Program Files\WindowsApps");

        Assert.Same(editor, matcher.OwnerOf("\"D:\\Contoso\\Editor\\bin\\update.exe\" --background")?.Program);
        Assert.Null(matcher.OwnerOf(@"D:\Contoso\tray.exe"));
        Assert.Null(matcher.OwnerOf(Path.Combine(common.InstallLocation, "svc.exe")));
        Assert.Null(matcher.OwnerOf(@"D:\Contoso\EditorTools\x.exe"));

        var app = matcher.OwnerOf(@"C:\Program Files\WindowsApps\Contoso.Notes_2.1.0.0_x64__8wekyb3d8bbwe\Notes.exe");
        Assert.Equal("Contoso.Notes (Windows app)", app?.DisplayName);
        Assert.Null(app?.Program);
    }

    [Fact]
    public void A_non_elevated_cli_stops_before_a_machine_wide_uninstall()
    {
        var machine = new InstalledProgram
        {
            DisplayName = "Acrobat",
            RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{AC76BA86}",
            Source = RegistrySource.HKLM_Uninstall,
        };
        var mine = new InstalledProgram
        {
            DisplayName = "Tool",
            RegistryPath = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Tool",
            Source = RegistrySource.HKCU_Uninstall,
        };

        Assert.Contains("elevated prompt", UninstallEngine.ElevationPreflight(machine, elevated: false));
        Assert.Equal(string.Empty, UninstallEngine.ElevationPreflight(machine, elevated: true));
        Assert.Equal(string.Empty, UninstallEngine.ElevationPreflight(mine, elevated: false));
    }
}
