using DeepPurge.Core.Execution;
using DeepPurge.Core.Models;
using DeepPurge.Core.Uninstall;

namespace DeepPurge.Tests;

public sealed class SilentSwitchDatabaseTests
{
    private const string Code = "{12345678-ABCD-4EF0-9876-0123456789AB}";

    [Theory]
    [InlineData("MsiExec.exe /I" + Code, "/X" + Code + " /qn /norestart")]
    [InlineData("msiexec /i " + Code + " INSTALLDIR=C:\\Apps\\I", "/X" + Code + " INSTALLDIR=C:\\Apps\\I /qn /norestart")]
    [InlineData("C:\\Windows\\System32\\MsiExec.exe /X" + Code + " /quiet", "/X" + Code + " /quiet")]
    [InlineData("\"C:\\Windows\\System32\\MsiExec.exe\" /I" + Code + " /L*v C:/Logs/install.log", "/X" + Code + " /L*v C:/Logs/install.log /qn /norestart")]
    public void Msi_commands_rewrite_only_the_product_code_token_and_launch_system_msiexec(string registered, string expectedArguments)
    {
        var program = new InstalledProgram { DisplayName = "App", UninstallString = registered };

        Assert.Equal("MSI", SilentSwitchDatabase.DetectFamily(program));
        Assert.True(SilentSwitchDatabase.TryResolveSilentCommand(program, out var silent));
        var psi = UninstallEngine.BuildUninstallerStartInfo(silent);
        Assert.Equal(WindowsExecutableResolver.ResolveSystemHelper("msiexec.exe"), psi.FileName);
        Assert.Equal(expectedArguments, psi.Arguments);
    }

    [Fact]
    public void Families_come_from_the_uninstaller_name_and_need_what_their_silent_mode_needs()
    {
        var root = Path.Combine(Path.GetTempPath(), $"DeepPurge_Silent_{Guid.NewGuid():N}");
        try
        {
            // A folder named msiexec is not Windows Installer.
            var tool = Path.Combine(root, "msiexec.exe-tools", "uninstall.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(tool)!);
            File.WriteAllText(tool, "");
            var notMsi = new InstalledProgram { UninstallString = $"{tool} /S" };
            Assert.NotEqual("MSI", SilentSwitchDatabase.DetectFamily(notMsi));
            Assert.Equal(tool, UninstallEngine.BuildUninstallerStartInfo(notMsi.UninstallString).FileName);

            // GoogleUpdate.exe, and an Update.exe with no packages folder, aren't Squirrel.
            var googleUpdate = new InstalledProgram { UninstallString = "\"C:\\Program Files\\Google\\Update\\GoogleUpdate.exe\" -uninstall" };
            Assert.False(SilentSwitchDatabase.TryResolveSilentCommand(googleUpdate, out _));
            var squirrelExe = Path.Combine(root, "Chat", "Update.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(squirrelExe)!);
            var squirrel = new InstalledProgram { UninstallString = $"\"{squirrelExe}\" --uninstall" };
            Assert.False(SilentSwitchDatabase.TryResolveSilentCommand(squirrel, out _));
            Directory.CreateDirectory(Path.Combine(root, "Chat", "packages"));
            Assert.True(SilentSwitchDatabase.TryResolveSilentCommand(squirrel, out var squirrelSilent));
            Assert.Equal($"\"{squirrelExe}\" --uninstall -s", squirrelSilent);

            // InstallShield goes silent only with a recorded response file beside its setup.exe.
            var setup = Path.Combine(root, "InstallShield Installation Information", Code, "setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
            var installShield = new InstalledProgram { UninstallString = $"\"{setup}\" -runfromtemp -removeonly" };
            Assert.False(SilentSwitchDatabase.TryResolveSilentCommand(installShield, out _));
            Assert.Equal(installShield.UninstallString, SilentSwitchDatabase.ResolveSilentCommand(installShield));
            var responseFile = Path.Combine(Path.GetDirectoryName(setup)!, SilentSwitchDatabase.InstallShieldResponseFile);
            File.WriteAllText(responseFile, "");
            Assert.True(SilentSwitchDatabase.TryResolveSilentCommand(installShield, out var issSilent));
            Assert.Equal($"\"{setup}\" -runfromtemp -removeonly -s -f1\"{responseFile}\"", issSilent);

            // With no silent form known, the engine runs the registered command, visibly.
            var (command, runsSilent) = UninstallEngine.ChooseUninstallCommand(googleUpdate, silent: true);
            Assert.Equal(googleUpdate.UninstallString, command);
            Assert.False(runsSilent);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
