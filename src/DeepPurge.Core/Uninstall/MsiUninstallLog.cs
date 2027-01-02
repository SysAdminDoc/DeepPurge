using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Schedule;

namespace DeepPurge.Core.Uninstall;

/// <summary>
/// Verbose Windows Installer logs for the uninstalls DeepPurge runs, and the
/// plain-language reason read back out of one when the uninstall fails.
/// The logs live in an administrator-owned ProgramData folder: msiexec runs
/// elevated, and a log path in a folder the desktop user owns could be
/// redirected with a junction into an elevated write anywhere.
/// </summary>
internal static partial class MsiUninstallLog
{
    internal const string VBScriptMessage =
        "This uninstaller needs VBScript. Turn on the VBScript optional feature " +
        "(Settings, System, Optional features), then try again.";

    // Windows Installer 1730: "You must be an Administrator to remove this application."
    internal const string ElevationMessage =
        "Windows Installer needs administrator rights to remove this program. " +
        "Run DeepPurge as administrator, or deeppurgecli from an elevated prompt, and try again.";

    private const int KeepLogs = 20;
    private const long MaxReadBytes = 8 * 1024 * 1024;

    [GeneratedRegex(@"(?i)\berror\s*:?\s*2738\b|could not access vbscript run ?time")]
    private static partial Regex VBScriptError();

    [GeneratedRegex(@"Action ended \d{1,2}:\d{2}:\d{2}: (?<name>[^.\s]+)\. Return value 3\.")]
    private static partial Regex FailedAction();

    [GeneratedRegex(@"(?i)(?:^|\s)[/-]l[a-z!*+]*(?=\s|""|$)")]
    private static partial Regex LogSwitch();

    /// <summary>
    /// Adds <c>/L*v "log"</c> to an msiexec launch that doesn't log already.
    /// False when the command logs on its own or isn't msiexec.
    /// </summary>
    internal static bool IsMsiexec(ProcessStartInfo psi)
        => Path.GetFileName(psi.FileName).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase);

    internal static bool TryAddLog(ProcessStartInfo psi, string logPath)
    {
        if (!IsMsiexec(psi)) return false;
        if (LogSwitch().IsMatch(psi.Arguments)) return false;
        psi.Arguments = $"{psi.Arguments.TrimEnd()} /L*v \"{logPath}\"";
        return true;
    }

    /// <summary>A new log path in the protected store, or null when this process can't protect it.</summary>
    internal static string? TryCreateLogPath()
    {
        if (!UserIdentity.IsProcessElevated) return null;
        try
        {
            var root = DataPaths.InstallerLogs;
            ScheduledExecutableStore.ProtectDirectory(Path.GetDirectoryName(root)!);
            ScheduledExecutableStore.ProtectDirectory(root);
            Prune(root);
            return Path.Combine(root, $"msi-uninstall-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}.log");
        }
        catch (Exception ex)
        {
            Log.Warn($"Windows Installer logging is off for this uninstall: {ex.Message}");
            return null;
        }
    }

    private static void Prune(string root)
    {
        foreach (var old in new DirectoryInfo(root).GetFiles("msi-uninstall-*.log")
                     .OrderByDescending(f => f.LastWriteTimeUtc)
                     .Skip(KeepLogs - 1))
        {
            if (!HandleBoundFileOperations.DeleteFileWithinScope(old.FullName, root, out var reason))
                Log.Warn($"Couldn't prune {old.FullName}: {reason}");
        }
    }

    /// <summary>The end of a log, UTF-16 or ANSI, or null when it can't be read.</summary>
    internal static string? ReadTail(string? logPath)
    {
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath)) return null;
        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bom = new byte[2];
            var unicode = stream.Read(bom, 0, 2) == 2 && bom[0] == 0xFF && bom[1] == 0xFE;
            var start = Math.Max(unicode ? 2 : 0, stream.Length - MaxReadBytes);
            if (unicode && start % 2 != 0) start++;
            stream.Position = start;
            var bytes = new byte[stream.Length - start];
            stream.ReadExactly(bytes);
            return (unicode ? Encoding.Unicode : Encoding.Default).GetString(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Couldn't read the Windows Installer log {logPath}: {ex.Message}");
            return null;
        }
    }

    /// <summary>What went wrong, in plain words, or null when there's nothing more specific to say.</summary>
    internal static string? Explain(int exitCode, string? log)
    {
        if (log is not null && VBScriptError().IsMatch(log)) return VBScriptMessage;
        switch (exitCode)
        {
            case 1618:
                return "Another installation is already running. Let it finish, or restart Windows, then try again.";
            case 1730:
                return ElevationMessage;
            case 1605:
                return "Windows Installer says this product isn't installed anymore, so it had nothing to remove.";
            case 1602:
                return "The uninstall was canceled before it finished.";
            case 1603:
                var action = log is null
                    ? null
                    : FailedAction().Matches(log)
                        .Select(m => m.Groups["name"].Value)
                        .FirstOrDefault(name => !name.Equals("INSTALL", StringComparison.OrdinalIgnoreCase) &&
                                                !name.Equals("ExecuteAction", StringComparison.OrdinalIgnoreCase));
                return action is null
                    ? "Windows Installer hit a fatal error (1603) while removing it."
                    : $"The uninstaller's \"{action}\" step failed (Windows Installer error 1603).";
            default:
                return null;
        }
    }
}
