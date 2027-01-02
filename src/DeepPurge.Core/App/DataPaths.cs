namespace DeepPurge.Core.App;

/// <summary>
/// Single source of truth for where DeepPurge stores per-user data.
///
/// Portable mode: if a file named <c>DeepPurge.portable</c> exists next to the
/// running exe, all state is redirected to <c>./Data/</c> beside the binary
/// (BCU pattern). Enables USB-stick / field deployment by sysadmins.
///
/// Installed mode: falls back to <c>%LocalAppData%\DeepPurge\</c>.
///
/// Resolution happens once per process via <see cref="Lazy{T}"/> — flipping
/// the marker file after launch requires a restart, which keeps the data
/// path stable for the life of the session.
/// </summary>
public static class DataPaths
{
    private const string PortableMarker = "DeepPurge.portable";

    private static readonly Lazy<string> _root = new(ResolveRoot);
    private static readonly Lazy<bool>   _portable = new(DetectPortable);

    public static bool   IsPortable => _portable.Value;
    public static string Root       => _root.Value;

    public static string Logs      => Ensure(Path.Combine(Root, "Logs"));
    public static string Backups   => Ensure(Path.Combine(Root, "Backups"));
    /// <summary>The ProgramData folder every administrator-owned store below lives in.</summary>
    public static string ProgramDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge");
    /// <summary>
    /// Elevated-only storage for authenticated registry rollback artifacts.
    /// This deliberately remains outside portable/per-user state: a backup
    /// consumed by an elevated restore must not be replaceable by the
    /// unelevated desktop user.
    /// </summary>
    public static string RegistryBackups => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "RegistryBackups");
    /// <summary>
    /// Administrator-owned driver packages exported before a pnputil removal.
    /// Driver rollback is an elevated operation, so the artifact root stays
    /// outside per-user/portable state and is validated as a protected scope.
    /// </summary>
    public static string DriverBackups => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "DriverBackups");
    /// <summary>
    /// Administrator-owned, read-only-to-the-desktop-user copies of the CLI
    /// used by highest-privilege scheduled tasks.
    /// </summary>
    public static string ScheduledTaskExecutables => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "ScheduledTasks");
    /// <summary>
    /// Administrator-owned list of local cleaner definitions approved to run
    /// elevated. It lives outside the per-user Cleaners folder so the
    /// desktop user can't approve their own edits.
    /// </summary>
    public static string CleanerApprovals => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "CleanerApprovals");
    /// <summary>
    /// Administrator-owned install traces. Only a trace saved here by an
    /// elevated DeepPurge can drive a replay uninstall.
    /// </summary>
    public static string InstallTraces => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "InstallTraces");
    /// <summary>
    /// Administrator-owned verbose Windows Installer logs from the MSI
    /// uninstalls DeepPurge runs elevated (the last 20 are kept).
    /// </summary>
    public static string InstallerLogs => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "InstallerLogs");
    /// <summary>
    /// Administrator-owned record of each service's start type before
    /// DeepPurge disabled it, read back when the service is enabled again.
    /// </summary>
    public static string ServiceStartHistory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "ServiceStartHistory");
    /// <summary>
    /// Administrator-owned record of the programs DeepPurge removed, the
    /// cleanup a restart still owes for each, and the last two inventory
    /// snapshots the Programs view's Changed filter compares.
    /// </summary>
    public static string RemovalHistory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "RemovalHistory");
    /// <summary>
    /// Administrator-owned copies of the cached Windows Installer packages
    /// the Junk Cleaner moved out of %WINDIR%\Installer, one folder per run,
    /// so a restore can put them back.
    /// </summary>
    public static string InstallerPackageBackups => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DeepPurge",
        "InstallerPackageBackups");
    public static string Snapshots => Ensure(Path.Combine(Root, "Snapshots"));
    public static string Cleaners  => Ensure(Path.Combine(Root, "Cleaners"));
    public static string Config    => Ensure(Path.Combine(Root, "Config"));

    public static string ThemeFile    => InDataFolder(Config, "theme.txt");
    public static string SettingsFile => InDataFolder(Config, "settings.json");

    /// <summary>
    /// A file path inside one of the data folders, refused when the file or
    /// any folder between it and <see cref="Root"/> is a link or junction.
    /// The elevated GUI writes here, and the desktop user owns this folder,
    /// so a planted junction would otherwise turn each write into an
    /// elevated write anywhere.
    /// </summary>
    public static string InDataFolder(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        ThrowIfLinked(path, Root);
        return path;
    }

    /// <summary>Create the portable marker next to the running exe.</summary>
    /// <exception cref="IOException">
    /// Thrown when the exe directory is read-only (e.g. Program Files without
    /// elevation). Callers should surface this to the user rather than silently
    /// succeeding with no effect.
    /// </exception>
    public static void EnablePortable()
    {
        var dir = AppContext.BaseDirectory;
        var path = Path.Combine(dir, PortableMarker);
        // Deliberately let IOException / UnauthorizedAccessException propagate.
        File.WriteAllText(path, "This file enables portable mode. Delete to use %LocalAppData%.\r\n");
    }

    public static bool TryEnablePortable(out string? errorMessage)
    {
        try { EnablePortable(); errorMessage = null; return true; }
        catch (Exception ex) { errorMessage = ex.Message; return false; }
    }

    // ═══════════════════════════════════════════════════════

    private static string? _portableDataOverride;

    /// <summary>
    /// Points this process at a portable install's Data folder. Scheduled
    /// jobs run a protected copy of the CLI that has no portable marker beside
    /// it, so the task passes the folder as its working directory instead.
    /// Must run before anything reads a data path.
    /// </summary>
    public static void UsePortableDataFolder(string dataFolder)
    {
        if (_root.IsValueCreated || _portable.IsValueCreated)
            throw new InvalidOperationException("Data paths were already in use.");
        var full = Path.GetFullPath(dataFolder).TrimEnd(Path.DirectorySeparatorChar);
        var install = Path.GetDirectoryName(full);
        if (!Directory.Exists(full) ||
            !Path.GetFileName(full).Equals("Data", StringComparison.OrdinalIgnoreCase) ||
            install == null ||
            !File.Exists(Path.Combine(install, PortableMarker)))
            throw new InvalidOperationException(
                $"{full} isn't the Data folder of a portable DeepPurge install (no {PortableMarker} beside it).");
        _portableDataOverride = full;
    }

    private static bool DetectPortable()
    {
        if (_portableDataOverride != null) return true;
        try
        {
            var exeDir = AppContext.BaseDirectory;
            return File.Exists(Path.Combine(exeDir, PortableMarker));
        }
        catch { /* init-time fallback — Log may not be available yet */ return false; }
    }

    private static string ResolveRoot()
    {
        if (_portableDataOverride != null) return _portableDataOverride;
        try
        {
            if (_portable.Value)
            {
                var dir = Path.Combine(AppContext.BaseDirectory, "Data");
                Directory.CreateDirectory(dir);
                return dir;
            }
            var appData = UserIdentity.RealLocalAppData;
            var root = Path.Combine(appData, "DeepPurge");
            Directory.CreateDirectory(root);
            return root;
        }
        catch
        {
            var fallback = Path.Combine(Path.GetTempPath(), "DeepPurge");
            try { Directory.CreateDirectory(fallback); } catch { /* init-time fallback — Log may not be available yet */ }
            return fallback;
        }
    }

    private static string Ensure(string path)
    {
        // Checked before and after creating, so CreateDirectory never walks a planted link.
        ThrowIfLinked(path, Root);
        try { Directory.CreateDirectory(path); } catch { /* init-time fallback — Log may not be available yet */ }
        ThrowIfLinked(path, Root);
        return path;
    }

    /// <summary>
    /// Throws when <paramref name="path"/> or any folder from it up to and
    /// including <paramref name="root"/> is a reparse point. Parts that don't
    /// exist yet are skipped.
    /// </summary>
    internal static void ThrowIfLinked(string path, string root)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var current = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var inside = current.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                     current.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        while (true)
        {
            if (IsReparsePoint(current))
                throw new UnauthorizedAccessException(
                    $"{current} is a link or junction inside DeepPurge's data folder, so DeepPurge won't write through it.");
            if (!inside || current.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)) return;
            var parent = Path.GetDirectoryName(current);
            if (parent is null) return;
            current = parent;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }
}
