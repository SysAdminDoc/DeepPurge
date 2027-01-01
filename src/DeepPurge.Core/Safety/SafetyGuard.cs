using DeepPurge.Core.App;

namespace DeepPurge.Core.Safety;

/// <summary>
/// Centralized safety validation for all destructive operations.
/// Every delete/modify operation MUST pass through SafetyGuard before execution.
/// </summary>
public static class SafetyGuard
{
    // ═══════════════════════════════════════════════════════
    //  DYNAMIC PATH ROOTS — never hardcode drive letters
    // ═══════════════════════════════════════════════════════

    private static readonly string WinDir =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string Sys32 =
        Environment.SystemDirectory;
    private static readonly string SysWow64 =
        Path.Combine(WinDir, "SysWOW64");
    private static readonly string ProgramFiles =
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string ProgramFilesX86 =
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    private static readonly string ProgramData =
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static readonly string SystemDrive =
        Path.GetPathRoot(WinDir) ?? @"C:\";
    internal static readonly string UsersDir =
        Path.Combine(SystemDrive.TrimEnd('\\'), "Users");

    // ═══════════════════════════════════════════════════════
    //  PROTECTED PATHS — NEVER delete anything under these
    // ═══════════════════════════════════════════════════════

    private static readonly HashSet<string> ProtectedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        WinDir,
        Sys32,
        SysWow64,
        Path.Combine(WinDir, "WinSxS"),
        Path.Combine(WinDir, "Boot"),
        Path.Combine(WinDir, "Fonts"),
        Path.Combine(WinDir, "Globalization"),
        Path.Combine(WinDir, "IME"),
        // Windows Installer needs the patch cache to remove or repair patches.
        Path.Combine(WinDir, "Installer", "$PatchCache$"),
        Path.Combine(WinDir, "rescache"),
        Path.Combine(WinDir, "Resources"),
        Path.Combine(WinDir, "servicing"),
        Path.Combine(WinDir, "SystemResources"),
        Path.Combine(ProgramFiles, "Windows Defender"),
        Path.Combine(ProgramFiles, "Windows Security"),
        Path.Combine(ProgramFiles, "Common Files", "microsoft shared"),
        Path.Combine(ProgramFilesX86, "Common Files"),
        Path.Combine(ProgramData, "Microsoft", "Windows"),
        Path.Combine(ProgramData, "Microsoft", "Windows Defender"),
        Path.Combine(SystemDrive.TrimEnd('\\'), "Recovery"),
        Path.Combine(SystemDrive.TrimEnd('\\'), "$Recycle.Bin"),
    };

    private static readonly HashSet<string> ProtectedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        Path.Combine(Sys32, "config", "SYSTEM"),
        Path.Combine(Sys32, "config", "SOFTWARE"),
        Path.Combine(Sys32, "config", "SAM"),
        Path.Combine(Sys32, "config", "SECURITY"),
        Path.Combine(Sys32, "config", "DEFAULT"),
        Path.Combine(SystemDrive.TrimEnd('\\'), "bootmgr"),
        Path.Combine(SystemDrive.TrimEnd('\\'), "BOOTNXT"),
    };

    private static readonly HashSet<string> ProtectedRegistryRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        @"HKLM\SYSTEM\CurrentControlSet\Control",
        @"HKLM\SYSTEM\CurrentControlSet\Enum",
        @"HKLM\SYSTEM\CurrentControlSet\Hardware Profiles",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Setup",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion",
        @"HKLM\SOFTWARE\Microsoft\Cryptography",
        @"HKLM\SOFTWARE\Policies",
        @"HKCU\SOFTWARE\Policies",
        @"HKLM\BCD00000000",
        @"HKLM\SAM",
        @"HKLM\SECURITY",
    };

    private static readonly HashSet<string> ProtectedServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows core
        "wuauserv", "BITS", "Winmgmt", "EventLog", "PlugPlay", "RpcSs", "RpcEptMapper",
        "DcomLaunch", "LSM", "SamSs", "LanmanServer", "LanmanWorkstation", "Dhcp",
        "Dnscache", "CryptSvc", "TrustedInstaller", "msiserver", "Spooler",
        "WinDefend", "MpsSvc", "SecurityHealthService", "wscsvc", "WdiServiceHost",
        "WdiSystemHost", "Schedule", "Themes", "AudioEndpointBuilder", "Audiosrv",
        "UserManager", "StateRepository", "StorSvc", "SystemEventsBroker",
        "TimeBrokerSvc", "TokenBroker", "CoreMessagingRegistrar",
        // Networking
        "Netman", "NlaSvc", "netprofm", "Wcmsvc", "WlanSvc", "iphlpsvc",
        "BFE", "mpssvc", "nsi",
        // Drivers / hardware
        "NTDS", "W32Time", "FontCache", "gpsvc",
        // Power / shell
        "Power", "ProfSvc", "ShellHWDetection", "SysMain", "TabletInputService",
    };

    private static readonly HashSet<string> ProtectedTaskPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        @"\Microsoft\Windows\",
        @"\Microsoft\Office\",
        @"\Microsoft\Edge\",
        @"\Microsoft\VisualStudio\",
    };

    /// <summary>
    /// Firewall rule display-name prefixes that must never be deleted.
    /// These are Windows Defender / Core Networking / system rules.
    /// </summary>
    private static readonly string[] ProtectedFirewallPrefixes =
    {
        "Core Networking",
        "Windows Defender",
        "Remote Desktop",
        "File and Printer Sharing",
        "Network Discovery",
        "@FirewallAPI.dll",
        "@%SystemRoot%",
    };

    // ═══════════════════════════════════════════════════════
    //  VALIDATION METHODS
    // ═══════════════════════════════════════════════════════

    /// <summary>Returns true if the file/folder path is safe to delete</summary>
    public static bool IsPathSafeToDelete(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        // Unknown user exclusions: refuse everything until settings are fixed.
        if (App.AppSettings.IsUnreadable) return false;

        if (path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment == ".."))
            return false;

        string normalized;
        try { normalized = NormalizePath(path); }
        catch { return false; }

        // User-defined exclusion list (global whitelist of protected paths)
        var excluded = App.AppSettings.Current.ExcludedPaths;
        if (excluded.Count > 0 && excluded.Any(ex =>
        {
            try { return IsSamePathOrDescendant(normalized, NormalizePath(ex)); }
            catch { return false; }
        }))
            return false;

        // Never delete protected files
        if (ProtectedFiles.Any(file =>
                normalized.Equals(NormalizePath(file), StringComparison.OrdinalIgnoreCase)))
            return false;

        // Windows itself and ProgramData\Microsoft\Windows are exact protected
        // roots because known cleanup targets live beneath them. Every other
        // protected directory is an immutable subtree.
        var programDataWindows = Path.Combine(ProgramData, "Microsoft", "Windows");
        foreach (var protectedDirValue in ProtectedDirectories)
        {
            var protectedDir = NormalizePath(protectedDirValue);
            if (normalized.Equals(protectedDir, StringComparison.OrdinalIgnoreCase))
                return false;

            var exactOnly =
                protectedDir.Equals(NormalizePath(WinDir), StringComparison.OrdinalIgnoreCase) ||
                protectedDir.Equals(NormalizePath(programDataWindows), StringComparison.OrdinalIgnoreCase);
            if (!exactOnly && IsSamePathOrDescendant(normalized, protectedDir))
                return false;
        }

        // Never delete if path IS a drive root.
        var root = Path.GetPathRoot(normalized);
        if (!string.IsNullOrEmpty(root) &&
            normalized.Equals(NormalizePath(root), StringComparison.OrdinalIgnoreCase))
            return false;

        // Never delete Desktop, Downloads, Documents, the other known
        // folders or the Program Files / ProgramData roots themselves.
        if (KnownFolders.IsKnownFolder(normalized))
            return false;

        // Never delete the Users folder itself or an immediate user profile root.
        var normalizedUsers = NormalizePath(UsersDir);
        if (normalized.Equals(normalizedUsers, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                Path.GetDirectoryName(normalized),
                normalizedUsers,
                StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    internal static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("A fully-qualified filesystem path is required.", nameof(path));
        if (HasNameWindowsWouldTrim(path))
            throw new ArgumentException(
                "A name ending in a space or period is changed by Windows path normalization, so it would point at a different file.",
                nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    // GetFullPath drops trailing spaces and periods from every name, so an enumerated
    // "foo " would resolve to its twin "foo". Extended-length paths are used as written.
    private static bool HasNameWindowsWouldTrim(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return false;
        foreach (var segment in path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0 || segment == "." || segment == "..") continue;
            if (segment[^1] is ' ' or '.') return true;
        }
        return false;
    }

    internal static bool IsSamePathOrDescendant(string path, string root)
    {
        var normalizedPath = NormalizePath(path);
        var normalizedRoot = NormalizePath(root);
        if (normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return true;

        var prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true if the registry path is safe to delete</summary>
    public static bool IsRegistryPathSafeToDelete(string regPath)
    {
        if (string.IsNullOrWhiteSpace(regPath)) return false;
        if (App.AppSettings.IsUnreadable) return false;
        if (IsCoreExecutableClass(regPath)) return false;

        var normalized = NormalizeRegistryRoot(regPath);
        foreach (var protectedRoot in ProtectedRegistryRoots)
        {
            if (normalized.StartsWith(protectedRoot, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Long hive names become short ones, and a user's hive under HKU
    /// (<c>HKU\S-1-5-21-...\</c>, which is where RegistryDeletion sends HKCU
    /// when elevated) becomes <c>HKCU\</c>, so the HKCU protections hold for
    /// every way of naming the same key.
    /// </summary>
    private static string NormalizeRegistryRoot(string regPath)
    {
        var path = regPath.Trim();
        foreach (var (longName, shortName) in new[]
                 {
                     (@"HKEY_LOCAL_MACHINE\", @"HKLM\"),
                     (@"HKEY_CURRENT_USER\", @"HKCU\"),
                     (@"HKEY_USERS\", @"HKU\"),
                     (@"HKEY_CLASSES_ROOT\", @"HKCR\"),
                 })
        {
            if (path.StartsWith(longName, StringComparison.OrdinalIgnoreCase))
            {
                path = shortName + path[longName.Length..];
                break;
            }
        }

        if (!path.StartsWith(@"HKU\", StringComparison.OrdinalIgnoreCase)) return path;
        var end = path.IndexOf('\\', 4);
        if (end < 0) return path;
        var hive = path[4..end];
        return hive.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase)
            ? path
            : @"HKCU\" + path[(end + 1)..];
    }

    /// <summary>The program file types whose shell verbs launch every .exe, .bat, .cmd and .com.</summary>
    private static readonly string[] CoreExecutableClasses = { "exefile", "batfile", "cmdfile", "comfile" };

    /// <summary>
    /// True for <c>{exefile,batfile,cmdfile,comfile}</c> and their <c>shell</c>
    /// verbs in HKCR or either Classes hive. Deleting <c>exefile\shell\open\command</c>
    /// stops every program from starting.
    /// </summary>
    private static bool IsCoreExecutableClass(string regPath)
    {
        var path = regPath.Trim().TrimEnd('\\');
        string? relative = null;
        foreach (var prefix in new[] { @"HKCR\", @"HKEY_CLASSES_ROOT\" })
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) relative = path[prefix.Length..];

        if (relative is null)
        {
            var marker = path.IndexOf(@"\Software\Classes\", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0) relative = path[(marker + @"\Software\Classes\".Length)..];
            else
            {
                marker = path.IndexOf(@"_Classes\", StringComparison.OrdinalIgnoreCase);
                if (marker >= 0) relative = path[(marker + @"_Classes\".Length)..];
            }
        }
        if (relative is null) return false;

        var parts = relative.Split('\\');
        if (!CoreExecutableClasses.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) return false;
        // DeepPurge's own "Uninstall with DeepPurge" verb has to stay removable.
        if (parts.Length >= 3 &&
            parts[1].Equals("shell", StringComparison.OrdinalIgnoreCase) &&
            parts[2].Equals(Shell.ShellExtensionRegistrar.VerbName, StringComparison.OrdinalIgnoreCase))
            return false;
        return parts.Length == 1 || parts[1].Equals("shell", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true if the service is safe to modify/delete</summary>
    public static bool IsServiceSafeToModify(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return false;
        if (App.AppSettings.IsUnreadable) return false;
        return !ProtectedServiceNames.Contains(serviceName);
    }

    /// <summary>Returns true if the scheduled task path is safe to delete</summary>
    public static bool IsTaskSafeToDelete(string taskPath)
    {
        if (string.IsNullOrWhiteSpace(taskPath)) return false;
        if (App.AppSettings.IsUnreadable) return false;
        return !ProtectedTaskPaths.Any(p =>
            taskPath.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns true if the firewall rule is safe to delete (not a core Windows rule)</summary>
    public static bool IsFirewallRuleSafeToDelete(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return false;
        if (App.AppSettings.IsUnreadable) return false;
        return !ProtectedFirewallPrefixes.Any(prefix =>
            displayName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns true if the PATH entry is safe to remove</summary>
    public static bool IsPathEntrySafeToRemove(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        if (App.AppSettings.IsUnreadable) return false;
        var expanded = UserContext.Current.ExpandVariables(directory);
        var lower = expanded.ToLowerInvariant();
        // Never remove Windows system paths, .NET runtime paths, or PowerShell paths
        if (lower.Contains(@"\windows\system32") ||
            lower.Contains(@"\windows\syswow64") ||
            lower.Contains(@"\dotnet") ||
            lower.Contains(@"\powershell") ||
            lower.Contains(@"\windowsapps"))
            return false;
        return true;
    }

    /// <summary>Returns true if the autorun entry is safe to delete (not a Windows component)</summary>
    public static bool IsAutorunSafeToDelete(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (App.AppSettings.IsUnreadable) return false;

        if (command.Contains(Sys32, StringComparison.OrdinalIgnoreCase) ||
            command.Contains(SysWow64, StringComparison.OrdinalIgnoreCase) ||
            command.Contains("securityhealthsystray", StringComparison.OrdinalIgnoreCase) ||
            command.Contains("windowsdefender", StringComparison.OrdinalIgnoreCase) ||
            command.Contains("ctfmon.exe", StringComparison.OrdinalIgnoreCase) ||
            command.Contains("onedrive", StringComparison.OrdinalIgnoreCase) ||
            command.Contains("msedge", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    /// <summary>Validate a junk file path — extra conservative for temp cleaning</summary>
    public static bool IsJunkPathSafeToDelete(string path)
    {
        if (!IsPathSafeToDelete(path)) return false;

        // Extra checks for junk cleaning
        var normalized = NormalizePath(path);

        // Never touch files in active user's profile root
        var userProfile = UserContext.Current.ProfilePath;
        if (normalized.Equals(userProfile, StringComparison.OrdinalIgnoreCase)) return false;

        // The one file allowed straight under the Windows folder: the full
        // crash dump, which Disk Cleanup offers as "System error memory dump files".
        if (normalized.Equals(NormalizePath(Path.Combine(WinDir, "MEMORY.DMP")), StringComparison.OrdinalIgnoreCase))
            return true;

        // Only delete from known-safe parent locations for junk
        var safeJunkParents = new[]
        {
            UserContext.Current.Temp,
            Path.Combine(WinDir, "Temp"),
            Path.Combine(WinDir, "Prefetch"),
            Path.Combine(WinDir, "Logs"),
            Path.Combine(WinDir, "SoftwareDistribution", "Download"),
            UserContext.Current.LocalAppData,
            UserContext.Current.RoamingAppData,
            Path.Combine(WinDir, "Minidump"),
            Path.Combine(ProgramData, "Microsoft", "Windows", "WER"),
        };

        return safeJunkParents.Any(parent =>
            !string.IsNullOrEmpty(parent) &&
            IsSamePathOrDescendant(normalized, NormalizePath(parent)));
    }

    /// <summary>
    /// The one allowance inside %WINDIR%\Installer: a cached .msi or .msp
    /// directly in that folder, never in a subfolder such as $PatchCache$.
    /// Passing this only means the path has the right shape; the caller
    /// must still prove no product or patch uses the file.
    /// </summary>
    public static bool IsWindowsInstallerPackagePath(string path)
        => IsWindowsInstallerPackagePath(path, Path.Combine(WinDir, "Installer"));

    internal static bool IsWindowsInstallerPackagePath(string path, string installerFolder)
    {
        if (!IsPathSafeToDelete(path)) return false;
        string normalized, folder;
        try
        {
            normalized = NormalizePath(path);
            folder = NormalizePath(installerFolder);
        }
        catch { return false; }

        if (!string.Equals(Path.GetDirectoryName(normalized), folder, StringComparison.OrdinalIgnoreCase))
            return false;
        var extension = Path.GetExtension(normalized);
        return extension.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".msp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true if the path is a reparse point (symlink, junction, mount point). Callers must NOT recurse into reparse points during deletion.</summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            return (attr & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Enumerates files recursively while skipping child reparse points (junctions, symlinks).
    /// Prevents a junction under a safe directory from redirecting enumeration into unrelated data.
    /// </summary>
    public static IEnumerable<string> SafeEnumerateFiles(string root, string pattern = "*")
    {
        if (!Directory.Exists(root)) yield break;

        IEnumerable<string> topFiles;
        try { topFiles = Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly); }
        catch { yield break; }
        foreach (var f in topFiles) yield return f;

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly); }
        catch { yield break; }
        foreach (var dir in subDirs)
        {
            if (IsReparsePoint(dir)) continue;
            foreach (var f in SafeEnumerateFiles(dir, pattern)) yield return f;
        }
    }

    /// <summary>
    /// Enumerates subdirectories recursively while skipping child reparse points.
    /// Results are deepest-first (longest path first) for safe bottom-up deletion.
    /// </summary>
    public static IEnumerable<string> SafeEnumerateDirectories(string root)
    {
        if (!Directory.Exists(root)) yield break;

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly).ToList(); }
        catch { yield break; }

        foreach (var dir in subDirs)
        {
            if (IsReparsePoint(dir)) continue;
            foreach (var child in SafeEnumerateDirectories(dir)) yield return child;
            yield return dir;
        }
    }

    /// <summary>
    /// Recursively deletes a directory tree through pinned, no-follow handles.
    /// The entire operation aborts if any root or child is a reparse point.
    /// </summary>
    public static bool SafeDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (HandleBoundFileOperations.DeleteDirectoryTree(path, out var reason))
            return true;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            Diagnostics.Log.Warn($"SafeDeleteDirectory '{path}': {reason}");
        }
        return false;
    }

    /// <summary>
    /// Deletes a single file through a pinned, no-follow handle. Locked files
    /// fail closed rather than queuing a path string that could drift before
    /// the next boot.
    /// </summary>
    public static bool SafeDeleteFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (HandleBoundFileOperations.DeleteFile(path, out var reason))
            return true;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            Diagnostics.Log.Warn($"SafeDeleteFile '{path}': {reason}");
        }
        return false;
    }

    /// <summary>
    /// Moves a file or directory to the Recycle Bin only after two no-follow
    /// handle validations agree on its final path and object identity. The
    /// outcome says where it went: recycled, deleted permanently by the shell
    /// (the bin couldn't take it), or left in place. A failed or cancelled
    /// shell operation is never retried with another delete call.
    /// </summary>
    internal static RecycleOutcome SafeMoveToRecycleBin(
        string path,
        bool isDirectory,
        string operation,
        out string reason)
    {
        if (!HandleBoundFileOperations.TryCaptureStablePathIdentity(
                path,
                isDirectory,
                out var finalPath,
                out _,
                out var sizeBytes,
                out reason))
            return RecycleOutcome.Failed;

        var outcome = RecycleBinOperation.Recycle(finalPath, isDirectory, sizeBytes, out reason);
        if (outcome == RecycleOutcome.Failed) return outcome;

        var recycled = outcome == RecycleOutcome.Recycled;
        Diagnostics.DeletionManifest.Record(
            finalPath,
            isDirectory ? "directory" : "file",
            sizeBytes,
            operation,
            outcome: recycled ? "Recycled" : "PermanentlyDeleted",
            recoverable: recycled);
        if (recycled && !UserContext.Current.IsProcessUser)
            reason = $"Moved to {RecycleBinRestorer.BinDescription}.";
        return outcome;
    }

    /// <summary>Get a human-readable safety assessment</summary>
    public static (bool Safe, string Reason) AssessOperation(string operationType, string target)
    {
        switch (operationType)
        {
            case "DeleteFile":
            case "DeleteFolder":
                if (!IsPathSafeToDelete(target))
                    return (false, $"Protected system path: {target}");
                break;
            case "DeleteRegistry":
                if (!IsRegistryPathSafeToDelete(target))
                    return (false, $"Protected registry key: {target}");
                break;
            case "DeleteService":
                if (!IsServiceSafeToModify(target))
                    return (false, $"Protected Windows service: {target}");
                break;
            case "DeleteTask":
                if (!IsTaskSafeToDelete(target))
                    return (false, $"Protected Windows task: {target}");
                break;
            case "DeleteFirewallRule":
                if (!IsFirewallRuleSafeToDelete(target))
                    return (false, $"Protected Windows firewall rule: {target}");
                break;
            case "RemovePathEntry":
                if (!IsPathEntrySafeToRemove(target))
                    return (false, $"Protected system PATH entry: {target}");
                break;
        }
        return (true, "OK");
    }
}
