using System.Diagnostics;
using System.Security.Principal;
using DeepPurge.Core.App;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Models;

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
