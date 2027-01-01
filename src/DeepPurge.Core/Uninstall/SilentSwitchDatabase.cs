using System.Text.RegularExpressions;
using DeepPurge.Core.Models;
using DeepPurge.Core.Registry;

namespace DeepPurge.Core.Uninstall;

/// <summary>
/// Curated silent-switch table, borrowed in concept from PatchMyPC / Ninite.
/// When the publisher hasn't written a proper <c>QuietUninstallString</c>,
/// we still usually know the silent flag from the installer family (NSIS,
/// InnoSetup, MSI, InstallShield, WiX, Nullsoft, Squirrel).
///
/// A family is recognized from the uninstaller's own file name, never a
/// substring of the whole command, and a family whose silent mode needs
/// something DeepPurge doesn't have (an InstallShield response file) gets no
/// switch at all. With no known switch the caller runs the uninstaller once,
/// as registered, instead of guessing.
/// </summary>
public static partial class SilentSwitchDatabase
{
    /// <summary>Per-family silent-uninstall flags, one token each.</summary>
    private static readonly Dictionary<string, string[]> FamilyFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["InnoSetup"] = new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART" },
        ["NSIS"]      = new[] { "/S" },
        ["WiX"]       = new[] { "/quiet", "/norestart" },
        ["Squirrel"]  = new[] { "--uninstall", "-s" },
        ["Nullsoft"]  = new[] { "/S" },
    };

    private static readonly string[] MsiQuietTokens = { "/qn", "/quiet", "/passive", "/qb", "/qb-", "/qr", "/q" };

    /// <summary>The response file an administrator records with <c>setup.exe -r -f1"...\uninstall.iss"</c>.</summary>
    internal const string InstallShieldResponseFile = "uninstall.iss";

    [GeneratedRegex(@"(?i)^unins\d{3}\.exe$")]
    private static partial Regex InnoUninstaller();

    /// <summary>
    /// Returns a best-effort silent uninstall command: the registry's
    /// QuietUninstallString when present, then the family table, then the
    /// raw UninstallString unchanged.
    /// </summary>
    public static string ResolveSilentCommand(InstalledProgram program)
        => TryResolveSilentCommand(program, out var command) ? command : program.UninstallString ?? "";

    /// <summary>
    /// False when no silent form is known, so the caller can run the
    /// registered uninstaller interactively rather than pretend it's silent.
    /// </summary>
    internal static bool TryResolveSilentCommand(InstalledProgram program, out string command)
    {
        if (!string.IsNullOrWhiteSpace(program.QuietUninstallString))
        {
            command = program.QuietUninstallString;
            return true;
        }

        command = program.UninstallString ?? "";
        if (string.IsNullOrWhiteSpace(command)) return false;

        switch (DetectFamily(program))
        {
            case "MSI":
                if (!MsiCommandLine.TryParse(command, out var msi) || msi.ProductCode is null) return false;
                var uninstall = msi.ToUninstall();
                command = HasToken(uninstall.Arguments, MsiQuietTokens)
                    ? uninstall.ToString()
                    : $"{uninstall} /qn /norestart";
                return true;

            case "InstallShield":
                var responseFile = Path.Combine(
                    Path.GetDirectoryName(UninstallerExecutable(command)) ?? "",
                    InstallShieldResponseFile);
                if (!Path.IsPathFullyQualified(responseFile) || !File.Exists(responseFile)) return false;
                command = AppendMissing(command, "-s");
                if (!command.Contains(" -f1", StringComparison.OrdinalIgnoreCase))
                    command += $" -f1\"{responseFile}\"";
                return true;

            case var family when FamilyFlags.TryGetValue(family, out var flags):
                command = AppendMissing(command, flags);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Detects the installer family from the uninstaller's file name
    /// (unins000.exe, au_.exe, uninst.exe, a Squirrel Update.exe, msiexec),
    /// then falls back to the scanner's heuristic.
    /// </summary>
    public static string DetectFamily(InstalledProgram program)
    {
        var command = program.UninstallString ?? "";
        if (MsiCommandLine.TryParse(command, out _)) return "MSI";

        var executable = UninstallerExecutable(command);
        var name = Path.GetFileName(executable);
        if (InnoUninstaller().IsMatch(name)) return "InnoSetup";
        if (name.Equals("au_.exe", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("uninst.exe", StringComparison.OrdinalIgnoreCase))
            return "NSIS";
        if (name.Equals("Update.exe", StringComparison.OrdinalIgnoreCase) && IsSquirrelRoot(executable))
            return "Squirrel";

        return InstalledProgramScanner.DetectInstallerType(program);
    }

    /// <summary>
    /// Squirrel installs keep Update.exe beside a <c>packages</c> folder in
    /// the app's root. Plenty of other Update.exe files don't.
    /// </summary>
    private static bool IsSquirrelRoot(string executable)
    {
        if (!Path.IsPathFullyQualified(executable)) return false;
        var folder = Path.GetDirectoryName(executable);
        return folder is not null && Directory.Exists(Path.Combine(folder, "packages"));
    }

    /// <summary>The executable part of a registered command, quoted or not.</summary>
    internal static string UninstallerExecutable(string command)
    {
        var text = command.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 0 ? text[1..end] : text.Trim('"');
        }
        for (var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
             exe > 0;
             exe = text.IndexOf(".exe", exe + 4, StringComparison.OrdinalIgnoreCase))
        {
            var end = exe + 4;
            if (end == text.Length || char.IsWhiteSpace(text[end])) return text[..end];
        }
        var space = text.IndexOf(' ');
        return space > 0 ? text[..space] : text;
    }

    private static string AppendMissing(string command, params string[] flags)
    {
        var result = command.TrimEnd();
        foreach (var flag in flags)
        {
            if (!HasToken(result, flag)) result += " " + flag;
        }
        return result;
    }

    private static bool HasToken(string command, params string[] tokens)
        => command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(part => tokens.Any(token => part.Equals(token, StringComparison.OrdinalIgnoreCase)));
}
