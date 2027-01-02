using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using DeepPurge.Core.App;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Diagnostics;

public enum SelfTestStatus { Ok, Warn, Fail, Skipped }

public record SelfTestResult(string Check, SelfTestStatus Status, string Detail, string? Hint = null);

/// <summary>
/// Diagnostic self-test that exercises each major scanner without touching
/// the filesystem or registry destructively. Used by <c>deeppurgecli doctor</c>
/// so users can report "it doesn't work" with concrete signal instead of
/// "nothing happens when I click it."
/// </summary>
public static class SelfTest
{
    public static IReadOnlyList<SelfTestResult> RunAll()
    {
        var results = new List<SelfTestResult>();

        // ── Environment ───────────────────────────────────────
        results.Add(CheckElevation());
        results.Add(CheckOsVersion());
        results.Add(CheckDataPaths());
        results.Add(CheckLogsWritable());

        // ── Scanners (read-only probes) ───────────────────────
        results.Add(CheckPnpUtil());
        results.Add(CheckWdiStartupInfo());
        results.Add(CheckRegistryAccess());
        results.Add(CheckShortcutsRoots());
        results.Add(CheckMappedDrives());
        results.AddRange(CheckPackageManagers());
        results.Add(CheckSchtasks());
        results.Add(CheckDriverStoreRepo());
        results.Add(CheckWinapp2Cached());
        results.Add(CheckSnapshotDir());
        results.Add(CheckSysmon());
        results.Add(CheckLoadedModuleFolders());

        return results;
    }

    private static readonly string[] StandardUserSids =
    {
        "S-1-1-0",      // Everyone
        "S-1-5-4",      // INTERACTIVE
        "S-1-5-11",     // Authenticated Users
        "S-1-5-32-545", // Users
    };

    /// <summary>
    /// Lists where this process's modules load from and flags any folder (or
    /// module file) a standard user could change. Elevated, that's a failure:
    /// whoever controls the folder controls code running with the admin token.
    /// SQLite is loaded first so its native DLL is included.
    /// </summary>
    public static SelfTestResult CheckLoadedModuleFolders()
    {
        const string name = "Loaded modules";
        try
        {
            try
            {
                using var probe = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
                probe.Open();
            }
            catch { /* SQLite missing is reported by the scanners that need it */ }

            var userSids = new HashSet<string>(StandardUserSids, StringComparer.OrdinalIgnoreCase);
            try { userSids.Add(UserIdentity.RealUserSid); } catch { }
            using (var self = WindowsIdentity.GetCurrent())
                if (self.User != null) userSids.Add(self.User.Value);

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var modules = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                .Select(m => m.FileName)
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var appFolders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var exposed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var module in modules)
            {
                var folder = Path.GetDirectoryName(module);
                if (string.IsNullOrEmpty(folder)) continue;
                var isWindows = SafetyGuard.IsSamePathOrDescendant(folder, windows);
                if (!isWindows) appFolders.Add(folder);
                if (UserCanChange(folder, directory: true, userSids) ||
                    UserCanChange(module, directory: false, userSids))
                    exposed.Add(isWindows ? module : folder);
            }

            var where = appFolders.Count == 0 ? "only Windows folders" : string.Join("; ", appFolders);
            if (exposed.Count == 0)
                return new(name, SelfTestStatus.Ok,
                    $"{modules.Count} modules; none from a folder a standard user can change. Non-Windows folders: {where}");

            bool elevated;
            using (var id = WindowsIdentity.GetCurrent())
                elevated = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            return new(name, elevated ? SelfTestStatus.Fail : SelfTestStatus.Warn,
                $"A standard user can change where these modules load from: {string.Join("; ", exposed)}",
                Hint: elevated
                    ? "Move DeepPurge into an administrator-owned folder such as C:\\Program Files\\DeepPurge before running it as administrator."
                    : "Fine for an unelevated run. Move DeepPurge into an administrator-owned folder before running it as administrator.");
        }
        catch (Exception ex)
        {
            return new(name, SelfTestStatus.Warn, $"Module folder check failed: {ex.Message}");
        }
    }

    private static bool UserCanChange(string path, bool directory, HashSet<string> userSids)
    {
        try
        {
            FileSystemSecurity security = directory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
                userSids.Contains(owner.Value))
                return true;

            var mutating = FileSystemRights.WriteData | FileSystemRights.AppendData |
                           FileSystemRights.Delete | FileSystemRights.ChangePermissions |
                           FileSystemRights.TakeOwnership;
            if (directory) mutating |= FileSystemRights.DeleteSubdirectoriesAndFiles;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
                if (!userSids.Contains(rule.IdentityReference.Value)) continue;
                if ((rule.FileSystemRights & mutating) != 0) return true;
            }
            return false;
        }
        catch { return false; }
    }

    // ═══════════════════════════════════════════════════════
    //  CHECKS
    // ═══════════════════════════════════════════════════════

    private static SelfTestResult CheckElevation()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            bool admin = principal.IsInRole(WindowsBuiltInRole.Administrator);
            return admin
                ? new("Elevation", SelfTestStatus.Ok,   "Running as Administrator")
                : new("Elevation", SelfTestStatus.Warn, "Not elevated — autorun / services / WDI reads may be empty",
                      Hint: "Relaunch from an elevated shell (Run as administrator).");
        }
        catch (Exception ex)
        {
            return new("Elevation", SelfTestStatus.Fail, ex.Message,
                Hint: "Run from an interactive Windows user session so the current identity can be inspected.");
        }
    }

    private static SelfTestResult CheckOsVersion()
    {
        var v = Environment.OSVersion.Version;
        var supported = v.Major >= 10;
        return supported
            ? new("OS version", SelfTestStatus.Ok,   $"Windows {v}")
            : new("OS version", SelfTestStatus.Fail, $"Needs Windows 10+; running {v}",
                Hint: "Run DeepPurge on Windows 10 or Windows 11.");
    }

    private static SelfTestResult CheckDataPaths()
    {
        try
        {
            _ = DataPaths.Root;
            var mode = DataPaths.IsPortable ? "portable" : "installed";
            return new("Data paths", SelfTestStatus.Ok, $"{mode} → {DataPaths.Root}");
        }
        catch (Exception ex)
        {
            return new("Data paths", SelfTestStatus.Fail, ex.Message,
                Hint: "Fix the profile/AppData path permissions, or enable portable mode from a writable folder.");
        }
    }

    private static SelfTestResult CheckLogsWritable()
    {
        try
        {
            var probe = Path.Combine(DataPaths.Logs, ".probe");
            File.WriteAllText(probe, "ok");
            if (!HandleBoundFileOperations.DeleteFileWithinScope(
                    probe,
                    DataPaths.Logs,
                    out var reason))
                throw new IOException(reason);
            return new("Logs writable", SelfTestStatus.Ok, DataPaths.Logs);
        }
        catch (Exception ex)
        {
            return new("Logs writable", SelfTestStatus.Fail, ex.Message,
                Hint: "Create the Logs folder and grant write permission, or move the portable build to a writable folder.");
        }
    }

    private static SelfTestResult CheckPnpUtil()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "pnputil.exe");
        return File.Exists(path)
            ? new("pnputil.exe",  SelfTestStatus.Ok, path)
            : new("pnputil.exe",  SelfTestStatus.Fail, "Not found — Driver Store tool disabled",
                Hint: "Restore %SystemRoot%\\System32\\pnputil.exe with DISM /Online /Cleanup-Image /RestoreHealth.");
    }

    private static SelfTestResult CheckWdiStartupInfo()
    {
        // Directory.Exists returns false on ACL-denied directories in .NET, which
        // would misdiagnose elevation issues as "directory missing." Instead, try
        // to enumerate and classify by the exception we actually get.
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "wdi", "LogFiles", "StartupInfo");
        try
        {
            var n = Directory.GetFiles(dir, "Startup*.xml").Length;
            return n > 0
                ? new("WDI StartupInfo", SelfTestStatus.Ok,   $"{Plural.Of(n, "trace file")} in {dir}")
                : new("WDI StartupInfo", SelfTestStatus.Warn, "Directory exists but no Startup*.xml",
                      Hint: "Reboot Windows once — the WDI trace is generated on next boot.");
        }
        catch (DirectoryNotFoundException)
        {
            return new("WDI StartupInfo", SelfTestStatus.Warn,
                "Directory missing (WDI not provisioned)",
                Hint: "Reboot Windows once — the WDI provider creates the trace directory on next boot.");
        }
        catch (UnauthorizedAccessException)
        {
            return new("WDI StartupInfo", SelfTestStatus.Warn, "Access denied",
                Hint: "Relaunch elevated — WDI logs are admin-only.");
        }
        catch (Exception ex)
        {
            return new("WDI StartupInfo", SelfTestStatus.Fail, ex.Message,
                Hint: "Relaunch elevated and reboot once if no WDI startup trace has been generated yet.");
        }
    }

    private static SelfTestResult CheckRegistryAccess()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            return k != null
                ? new("Registry access", SelfTestStatus.Ok,   "HKLM\\...\\Uninstall readable")
                : new("Registry access", SelfTestStatus.Warn, "HKLM\\...\\Uninstall returned null",
                    Hint: "Verify HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall exists on this Windows image.");
        }
        catch (Exception ex)
        {
            return new("Registry access", SelfTestStatus.Fail, ex.Message,
                Hint: "Relaunch elevated and confirm registry access is not blocked by policy.");
        }
    }

    private static SelfTestResult CheckMappedDrives()
    {
        var hidden = MappedDrives.HiddenFromThisProcess();
        return hidden.Count == 0
            ? new("Mapped drives", SelfTestStatus.Ok, "no mapped drive is hidden from this process")
            : new("Mapped drives", SelfTestStatus.Warn,
                $"not visible here: {string.Join(", ", hidden.Select(d => $"{d.Letter}: ({d.RemotePath})"))}",
                "Drives mapped in your own session aren't visible to an elevated process. Scan the UNC path instead.");
    }

    private static SelfTestResult CheckShortcutsRoots()
    {
        try
        {
            int found = 0;
            foreach (var d in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            })
            {
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) found++;
            }
            return found > 0
                ? new("Shortcut roots", SelfTestStatus.Ok, $"{found}/3 roots accessible")
                : new("Shortcut roots", SelfTestStatus.Warn, "0/3 roots accessible",
                    Hint: "Run under a normal user profile with Desktop and Start Menu folders available.");
        }
        catch (Exception ex)
        {
            return new("Shortcut roots", SelfTestStatus.Fail, ex.Message,
                Hint: "Check profile shell-folder permissions and rerun under the affected user account.");
        }
    }

    private static IEnumerable<SelfTestResult> CheckPackageManagers()
        => PackageManagerScanner.GetSourceHealth().Select(h => new SelfTestResult(
            $"Package source: {h.Source}",
            h.Status,
            (string.IsNullOrWhiteSpace(h.Version)
                ? $"{h.Detail}; {h.LastScannerStatus}"
                : $"{h.Detail}; version {h.Version}; {h.LastScannerStatus}") +
            (string.IsNullOrWhiteSpace(h.Root) ? "" : $"; resolved {h.Root}"),
            h.Hint));

    private static SelfTestResult CheckSchtasks()
    {
        try
        {
            var path = WindowsExecutableResolver.ResolveSystemHelper("schtasks.exe");
            return ProbeExe(path, "/?")
                ? new("schtasks", SelfTestStatus.Ok, $"Available at {path}")
                : new("schtasks", SelfTestStatus.Fail, "Protected schtasks.exe could not be started",
                    Hint: "Repair Windows system files and verify the Task Scheduler service is enabled.");
        }
        catch (Exception ex)
        {
            return new("schtasks", SelfTestStatus.Fail, ex.Message,
                Hint: "Restore %SystemRoot%\\System32\\schtasks.exe with DISM and SFC.");
        }
    }

    private static SelfTestResult CheckDriverStoreRepo()
    {
        var repo = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "DriverStore", "FileRepository");
        return Directory.Exists(repo)
            ? new("DriverStore", SelfTestStatus.Ok, repo)
            : new("DriverStore", SelfTestStatus.Warn, "FileRepository missing — sizes will be zero",
                  Hint: "This is a stock Windows path; its absence usually means an extremely locked-down image.");
    }

    private static SelfTestResult CheckWinapp2Cached()
    {
        var path = Path.Combine(DataPaths.Cleaners, "winapp2.ini");
        return File.Exists(path)
            ? new("winapp2.ini", SelfTestStatus.Ok,   $"{new FileInfo(path).Length / 1024} KB cached")
            : new("winapp2.ini", SelfTestStatus.Warn, "Not downloaded yet",
                  Hint: $"Open the Community Cleaners panel, or place winapp2.ini in {DataPaths.Cleaners}.");
    }

    private static SelfTestResult CheckSnapshotDir()
    {
        try
        {
            var count = Directory.Exists(DataPaths.Snapshots)
                ? Directory.GetFiles(DataPaths.Snapshots, "*.snapshot.json.gz").Length
                : 0;
            return new("Snapshots dir", SelfTestStatus.Ok, $"{count} snapshots in {DataPaths.Snapshots}");
        }
        catch (Exception ex)
        {
            return new("Snapshots dir", SelfTestStatus.Fail, ex.Message,
                Hint: "Create the Snapshots folder and grant write permission, or enable portable mode from a writable folder.");
        }
    }

    private static SelfTestResult CheckSysmon()
    {
        try
        {
            var available = InstallMonitor.SysmonReader.IsAvailable();
            return available
                ? new("Sysmon", SelfTestStatus.Ok, "Sysmon event log detected — install monitoring will capture registry changes via Sysmon")
                : new("Sysmon", SelfTestStatus.Warn, "Sysmon not installed or not running",
                    Hint: "Install Sysmon (sysinternals.com) or enable the built-in Sysmon on Windows 11 26H2+ for enhanced install monitoring.");
        }
        catch (Exception ex)
        {
            return new("Sysmon", SelfTestStatus.Warn, $"Sysmon check failed: {ex.Message}");
        }
    }

    private static bool ProbeExe(string file, string args)
    {
        try
        {
            var result = ExternalProcessRunner.Run(new ExternalProcessCommand(file)
            {
                Arguments = args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                Timeout = TimeSpan.FromSeconds(3),
            });
            return result.Started && !result.TimedOut;
        }
        catch { return false; }
    }
}
