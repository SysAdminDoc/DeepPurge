using System.Diagnostics;
using System.Text;
using DeepPurge.Core.Uninstall;

namespace DeepPurge.Tests;

public sealed class MsiUninstallLogTests
{
    // Excerpts in the shape msiexec /L*v writes them.
    private const string VBScriptLog =
        "MSI (s) (A4:3C) [14:02:10:511]: Doing action: RemoveLegacyConfig\r\n" +
        "Action start 14:02:10: RemoveLegacyConfig.\r\n" +
        "MSI (s) (A4:3C) [14:02:10:530]: Product: Fixture App -- Error 2738. Could not access VBScript run time for custom action .\r\n" +
        "Action ended 14:02:10: RemoveLegacyConfig. Return value 3.\r\n" +
        "Action ended 14:02:10: INSTALL. Return value 3.\r\n";

    private const string CustomActionLog =
        "Action start 14:05:01: StopFixtureService.\r\n" +
        "CustomAction StopFixtureService returned actual error code 1603 (note this may not be 100% accurate if translation happened inside sandbox)\r\n" +
        "Action ended 14:05:02: StopFixtureService. Return value 3.\r\n" +
        "Action ended 14:05:02: INSTALL. Return value 3.\r\n";

    [Fact]
    public void Installer_logs_turn_into_plain_reasons()
    {
        var file = Path.Combine(Path.GetTempPath(), $"DeepPurge_msi_{Guid.NewGuid():N}.log");
        try
        {
            // Verbose logs are UTF-16 with a BOM.
            File.WriteAllText(file, VBScriptLog, Encoding.Unicode);
            Assert.Equal(MsiUninstallLog.VBScriptMessage, MsiUninstallLog.Explain(1603, MsiUninstallLog.ReadTail(file)));
        }
        finally { File.Delete(file); }

        Assert.Equal(
            "The uninstaller's \"StopFixtureService\" step failed (Windows Installer error 1603).",
            MsiUninstallLog.Explain(1603, CustomActionLog));
        Assert.Equal("Windows Installer hit a fatal error (1603) while removing it.", MsiUninstallLog.Explain(1603, null));
        Assert.StartsWith("Another installation is already running", MsiUninstallLog.Explain(1618, null));
        Assert.Equal(MsiUninstallLog.ElevationMessage, MsiUninstallLog.Explain(1730, CustomActionLog));
        Assert.Null(MsiUninstallLog.Explain(1, "nothing useful"));
    }

    [Fact]
    public void A_log_is_added_only_to_msiexec_launches_that_dont_log_already()
    {
        var msiexec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        var plain = new ProcessStartInfo(msiexec, "/X{12345678-ABCD-4EF0-9876-0123456789AB} /qn");
        Assert.True(MsiUninstallLog.TryAddLog(plain, @"C:\ProgramData\DeepPurge\InstallerLogs\a.log"));
        Assert.EndsWith(@"/qn /L*v ""C:\ProgramData\DeepPurge\InstallerLogs\a.log""", plain.Arguments);

        var logged = new ProcessStartInfo(msiexec, "/X{12345678-ABCD-4EF0-9876-0123456789AB} /l*vx C:/Logs/own.log");
        Assert.False(MsiUninstallLog.TryAddLog(logged, @"C:\x.log"));
        Assert.False(MsiUninstallLog.TryAddLog(new ProcessStartInfo(@"C:\App\unins000.exe", "/SILENT"), @"C:\x.log"));
    }
}
