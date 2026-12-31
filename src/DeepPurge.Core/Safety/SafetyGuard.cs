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
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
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

        foreach (var protectedRoot in ProtectedRegistryRoots)
        {
            if (regPath.StartsWith(protectedRoot, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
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
    /// handle validations agree on its final path and object identity.
    /// </summary>
    public static bool SafeMoveToRecycleBin(
        string path,
        bool isDirectory,
        out string reason)
        => SafeMoveToRecycleBin(path, isDirectory, "recycle", out reason);

    internal static bool SafeMoveToRecycleBin(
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
            return false;

        try
        {
            if (TryMoveToRecycleBinWithFileOperation(
                    finalPath,
                    out var fileOperationReason))
            {
                Diagnostics.DeletionManifest.Record(
                    finalPath,
                    isDirectory ? "directory" : "file",
                    sizeBytes,
                    operation,
                    outcome: "Recycled",
                    recoverable: true);
                reason = "";
                return true;
            }

            var shellOperation = new ShellFileOperation
            {
                Function = ShellDelete,
                From = finalPath + '\0' + '\0',
                Flags = ShellAllowUndo | ShellNoConfirmation |
                        ShellNoErrorUi | ShellSilent,
            };
            var result = SHFileOperation(ref shellOperation);
            if (result != 0 || shellOperation.AnyOperationsAborted)
            {
                reason = shellOperation.AnyOperationsAborted
                    ? "The Recycle Bin operation was cancelled."
                    : $"The Recycle Bin operation failed with code {result}.";
                return false;
            }

            if (File.Exists(finalPath) || Directory.Exists(finalPath))
            {
                reason = "The Recycle Bin operation returned success but the target still exists.";
                return false;
            }

            Diagnostics.DeletionManifest.Record(
                finalPath,
                isDirectory ? "directory" : "file",
                sizeBytes,
                operation,
                outcome: "Recycled",
                recoverable: true);
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Uses the supported Vista+ IFileOperation shell contract for ordinary
    /// recoverable cleanup. A legacy SHFileOperation fallback remains for
    /// machines where the COM class is unavailable or rejects the item.
    /// </summary>
    private static bool TryMoveToRecycleBinWithFileOperation(
        string finalPath,
        out string reason)
    {
        reason = "IFileOperation is unavailable.";
        object? operation = null;
        object? item = null;
        try
        {
            var operationType = Type.GetTypeFromCLSID(
                FileOperationClsid,
                throwOnError: false);
            if (operationType == null ||
                Activator.CreateInstance(operationType) is not IFileOperation fileOperation)
                return false;

            operation = fileOperation;
            var flags = (uint)(ShellAllowUndo | ShellNoConfirmation |
                               ShellNoErrorUi | ShellSilent);
            if (fileOperation.SetOperationFlags(flags) != 0)
            {
                reason = "IFileOperation rejected its operation flags.";
                return false;
            }

            var shellItemId = ShellItemIid;
            var hr = SHCreateItemFromParsingName(
                finalPath,
                IntPtr.Zero,
                ref shellItemId,
                out var shellItem);
            if (hr != 0 || shellItem == null)
            {
                reason = $"IFileOperation could not bind the target (HRESULT 0x{hr:X8}).";
                return false;
            }

            item = shellItem;
            if (fileOperation.DeleteItem(shellItem, null) != 0 ||
                fileOperation.PerformOperations() != 0)
            {
                reason = "IFileOperation failed to submit the Recycle Bin operation.";
                return false;
            }

            if (fileOperation.GetAnyOperationsAborted(out var aborted) != 0 || aborted)
            {
                reason = "The IFileOperation Recycle Bin operation was cancelled.";
                return false;
            }

            if (File.Exists(finalPath) || Directory.Exists(finalPath))
            {
                reason = "IFileOperation returned success but the target still exists.";
                return false;
            }

            reason = "";
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or
                                   UnauthorizedAccessException or
                                   PlatformNotSupportedException)
        {
            reason = ex.Message;
            return false;
        }
        finally
        {
            if (item != null && Marshal.IsComObject(item))
                Marshal.FinalReleaseComObject(item);
            if (operation != null && Marshal.IsComObject(operation))
                Marshal.FinalReleaseComObject(operation);
        }
    }

    private const uint ShellDelete = 0x0003;
    private const ushort ShellSilent = 0x0004;
    private const ushort ShellNoConfirmation = 0x0010;
    private const ushort ShellAllowUndo = 0x0040;
    private const ushort ShellNoErrorUi = 0x0400;
    private static readonly Guid FileOperationClsid =
        new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid ShellItemIid =
        new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    [ComImport]
    [Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        uint Advise([MarshalAs(UnmanagedType.Interface)] object sink, out uint cookie);
        uint Unadvise(uint cookie);
        uint SetOperationFlags(uint flags);
        uint SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        uint SetProgressDialog([MarshalAs(UnmanagedType.Interface)] object dialog);
        uint SetProperties([MarshalAs(UnmanagedType.Interface)] object properties);
        uint RenameItem(
            [MarshalAs(UnmanagedType.Interface)] object item,
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.Interface)] object sink);
        uint RenameItems(
            [MarshalAs(UnmanagedType.Interface)] object items,
            [MarshalAs(UnmanagedType.LPWStr)] string name);
        uint MoveItem(
            [MarshalAs(UnmanagedType.Interface)] object item,
            [MarshalAs(UnmanagedType.Interface)] object destination,
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.Interface)] object sink);
        uint MoveItems(
            [MarshalAs(UnmanagedType.Interface)] object items,
            [MarshalAs(UnmanagedType.Interface)] object destination);
        uint CopyItem(
            [MarshalAs(UnmanagedType.Interface)] object item,
            [MarshalAs(UnmanagedType.Interface)] object destination,
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.Interface)] object sink);
        uint CopyItems(
            [MarshalAs(UnmanagedType.Interface)] object items,
            [MarshalAs(UnmanagedType.Interface)] object destination);
        uint DeleteItem(
            [MarshalAs(UnmanagedType.Interface)] object item,
            [MarshalAs(UnmanagedType.Interface)] object? sink);
        uint DeleteItems(
            [MarshalAs(UnmanagedType.Interface)] object items,
            [MarshalAs(UnmanagedType.Interface)] object sink);
        uint NewItem(
            [MarshalAs(UnmanagedType.Interface)] object destination,
            uint attributes,
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string templateName,
            [MarshalAs(UnmanagedType.Interface)] object sink);
        uint PerformOperations();
        uint GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string path,
        IntPtr bindContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileOperation
    {
        internal IntPtr Window;
        internal uint Function;
        [MarshalAs(UnmanagedType.LPWStr)] internal string From;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? To;
        internal ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] internal bool AnyOperationsAborted;
        internal IntPtr NameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShellFileOperation fileOperation);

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
