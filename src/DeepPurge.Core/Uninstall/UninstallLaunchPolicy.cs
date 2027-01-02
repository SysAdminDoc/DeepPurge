using System.Diagnostics;
using System.Security.Principal;
using DeepPurge.Core.App;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Uninstall;

public enum UninstallLaunchRoute
{
    /// <summary>Run with this process's token (machine-wide entries, or a non-elevated run).</summary>
    CurrentProcess,
    /// <summary>Run with the desktop user's own, non-elevated token.</summary>
    OriginalUser,
    /// <summary>Never run: the per-user entry belongs to an account we have no token for.</summary>
    Refused,
}

/// <summary>
/// Decides which token runs a registered uninstall string. Per-user entries
/// (HKCU, HKU\&lt;SID&gt;) can be written by any unelevated process the user
/// runs, so they never run with the admin token. They run as their owner,
/// or not at all.
/// </summary>
internal static class UninstallLaunchPolicy
{
    internal static (UninstallLaunchRoute Route, string Reason) Choose(InstalledProgram program)
        => Choose(
            program,
            CurrentSid(),
            UserIdentity.RealUserSid,
            HkcuOwnerSid(),
            OriginalUserProcessLauncher.RequiresTokenBroker);

    internal static (UninstallLaunchRoute Route, string Reason) Choose(
        InstalledProgram program,
        string currentSid,
        string desktopSid,
        string hkcuOwnerSid,
        bool elevated)
    {
        if (!IsPerUser(program))
            return (UninstallLaunchRoute.CurrentProcess, string.Empty);

        var owner = !string.IsNullOrEmpty(program.OwnerSid)
            ? program.OwnerSid
            : program.RegistryPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) ||
              program.Source == RegistrySource.HKCU_Uninstall
                ? hkcuOwnerSid
                : string.Empty;

        if (string.IsNullOrEmpty(owner))
            return (UninstallLaunchRoute.Refused,
                "The account this per-user program belongs to couldn't be determined, so DeepPurge won't run its uninstaller with administrator rights.");

        if (!elevated)
            return owner.Equals(currentSid, StringComparison.OrdinalIgnoreCase)
                ? (UninstallLaunchRoute.CurrentProcess, string.Empty)
                : (UninstallLaunchRoute.Refused, OtherAccountReason);

        return !string.IsNullOrEmpty(desktopSid) && owner.Equals(desktopSid, StringComparison.OrdinalIgnoreCase)
            ? (UninstallLaunchRoute.OriginalUser, string.Empty)
            : (UninstallLaunchRoute.Refused, OtherAccountReason);
    }

    /// <summary>
    /// NSIS, Inno and most EXE uninstallers delete their whole install folder,
    /// so one registered at a drive root, a shell folder, a profile or a folder
    /// that holds other programs takes everything in it (BCU #504). Windows
    /// Installer removes only its own components and isn't refused.
    /// Returns the refusal text, or empty when the folder is safe to hand over.
    /// </summary>
    internal static string InstallFolderRefusal(InstalledProgram program, IEnumerable<InstalledProgram> inventory)
    {
        if (program.IsWindowsInstaller) return string.Empty;
        return ClassifyInstallFolder(program, inventory, out var folder, out var other) switch
        {
            InstallFolderKind.DriveRoot =>
                $"Its install folder is the drive root {folder}, and this uninstaller deletes its install folder. DeepPurge won't run it.",
            InstallFolderKind.SharedFolder =>
                $"Its install folder is {folder}, which holds other files, and this uninstaller deletes its install folder. DeepPurge won't run it.",
            InstallFolderKind.HoldsAnotherProgram =>
                $"Its install folder {folder} also holds {other!.DisplayName}, which this uninstaller could delete with it. DeepPurge won't run it.",
            _ => string.Empty,
        };
    }

    /// <summary>
    /// Why Forced Uninstall shouldn't start from a program's install folder,
    /// or empty when it can. Applies to every kind of entry, Windows Installer
    /// ones included, since the forced scan treats the whole folder as the
    /// program's.
    /// </summary>
    internal static string ForcedFolderProblem(InstalledProgram program, IEnumerable<InstalledProgram> inventory)
        => ClassifyInstallFolder(program, inventory, out var folder, out var other) switch
        {
            InstallFolderKind.DriveRoot => $"{folder} is a drive root",
            InstallFolderKind.SharedFolder => $"{folder} is a Windows or profile folder that holds other files",
            InstallFolderKind.HoldsAnotherProgram => $"{folder} also holds {other!.DisplayName}",
            _ => string.Empty,
        };

    private enum InstallFolderKind { Own, Unreadable, DriveRoot, SharedFolder, HoldsAnotherProgram }

    private static InstallFolderKind ClassifyInstallFolder(
        InstalledProgram program,
        IEnumerable<InstalledProgram> inventory,
        out string folder,
        out InstalledProgram? other)
    {
        other = null;
        if (!TryNormalizeFolder(program.InstallLocation, out folder)) return InstallFolderKind.Unreadable;
        if (string.Equals(Path.GetPathRoot(folder), folder, StringComparison.OrdinalIgnoreCase))
            return InstallFolderKind.DriveRoot;
        if (KnownFolders.IsKnownFolder(folder) || IsProfileFolder(folder))
            return InstallFolderKind.SharedFolder;

        foreach (var candidate in inventory)
        {
            if (ReferenceEquals(candidate, program) ||
                (!string.IsNullOrEmpty(candidate.RegistryPath) &&
                 candidate.RegistryPath.Equals(program.RegistryPath, StringComparison.OrdinalIgnoreCase)) ||
                !TryNormalizeFolder(candidate.InstallLocation, out var otherFolder))
                continue;
            if (otherFolder.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                other = candidate;
                return InstallFolderKind.HoldsAnotherProgram;
            }
        }
        return InstallFolderKind.Own;
    }

    private static bool IsProfileFolder(string folder)
    {
        var usersRoot = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return !string.IsNullOrEmpty(usersRoot) &&
               (folder.Equals(usersRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetDirectoryName(folder), usersRoot, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Full path without a trailing separator; a bare "C:" means the root "C:\".</summary>
    internal static bool TryNormalizeFolder(string? path, out string folder)
    {
        folder = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 2 && trimmed[1] == ':') trimmed += Path.DirectorySeparatorChar;
        try
        {
            if (!Path.IsPathFullyQualified(trimmed)) return false;
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            return true;
        }
        catch { return false; }
    }

    internal const string OtherAccountReason =
        "This program is installed for another account. Sign in as that user to uninstall it; DeepPurge won't run a per-user uninstaller with administrator rights.";

    internal static bool IsPerUser(InstalledProgram program)
        => program.Source == RegistrySource.HKCU_Uninstall ||
           program.RegistryPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) ||
           program.RegistryPath.StartsWith(@"HKU\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The user's token runs the same executable and arguments, unchanged.</summary>
    internal static ExternalProcessCommand ToOriginalUserCommand(ProcessStartInfo psi)
        => new(psi.FileName)
        {
            RawArguments = psi.Arguments,
            CreateNoWindow = psi.CreateNoWindow,
            ExecutionContext = ExternalProcessExecutionContext.OriginalInteractiveUser,
        };

    /// <summary>Whose hive HKCU is: the desktop user's under Administrator Protection, else this process's.</summary>
    internal static string HkcuOwnerSid()
        => UserIdentity.IsSmaaElevated ? UserIdentity.RealUserSid : CurrentSid();

    private static string CurrentSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? string.Empty;
        }
        catch { return string.Empty; }
    }
}
