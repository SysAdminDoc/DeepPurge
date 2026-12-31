using DeepPurge.Core.Models;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public sealed class UninstallLeftoverSelectionTests
{
    private const string UninstallKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FakeApp";
    private const string InstallFolder = @"C:\Program Files\FakeApp";

    [Fact]
    public void Failed_uninstaller_leaves_the_install_folder_unselected()
    {
        var program = NewProgram();
        var result = new UninstallResult { Success = false, Outcome = UninstallOutcome.Failed, ExitCode = 1603 };

        var reason = UninstallEngine.GetUnconfirmedRemovalReason(result, program, _ => false, _ => false);
        Assert.NotNull(reason);

        var scan = ScanWithInstallFolder(program);
        UninstallEngine.MarkLeftoversReviewOnly(scan, reason!);

        var folder = Assert.Single(scan.FileLeftovers);
        Assert.False(folder.IsSelected);
        Assert.False(folder.IsAutoRemovalEligible);
        Assert.True(folder.Confidence >= LeftoverConfidence.Moderate);
    }

    [Fact]
    public void Successful_exit_with_the_uninstall_key_still_present_is_not_confirmed()
    {
        var program = NewProgram();
        var result = new UninstallResult { Success = true, Outcome = UninstallOutcome.Completed };

        var keyLeft = UninstallEngine.GetUnconfirmedRemovalReason(
            result, program, path => path == UninstallKey, _ => false);
        var exeLeft = UninstallEngine.GetUnconfirmedRemovalReason(
            result, program, _ => false, path => path == @"C:\Program Files\FakeApp\fake.exe");
        var gone = UninstallEngine.GetUnconfirmedRemovalReason(result, program, _ => false, _ => false);

        Assert.Contains("Uninstall entry", keyLeft);
        Assert.Contains("main executable", exeLeft);
        Assert.Null(gone);
    }

    private static InstalledProgram NewProgram() => new()
    {
        DisplayName = "FakeApp",
        RegistryPath = UninstallKey,
        InstallLocation = InstallFolder,
        DisplayIconPath = @"""C:\Program Files\FakeApp\fake.exe"",0",
        UninstallString = @"""C:\Program Files\FakeApp\unins000.exe""",
    };

    private static ScanResult ScanWithInstallFolder(InstalledProgram program) => new()
    {
        Program = program,
        FileLeftovers =
        {
            new LeftoverItem
            {
                Path = InstallFolder,
                DisplayPath = InstallFolder,
                Type = LeftoverType.Folder,
                Confidence = LeftoverConfidence.Safe,
                IsSelected = true,
                IsAutoRemovalEligible = true,
                Details = "Program install directory (still exists after uninstall)",
            },
        },
    };
}
