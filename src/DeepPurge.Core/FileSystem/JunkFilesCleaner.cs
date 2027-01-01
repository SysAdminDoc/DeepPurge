using DeepPurge.Core.App;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.FileSystem;

public class JunkCategory : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<JunkFile> Files { get; set; } = new();
    public long TotalSize => Files.Sum(f => f.Size);

    /// <summary>
    /// Listed so the space is visible, but never deleted: its files sit
    /// where <see cref="SafetyGuard.IsJunkPathSafeToDelete"/> refuses to
    /// delete. It can't be selected and adds nothing to reclaimable totals.
    /// </summary>
    public bool IsReportOnly
    {
        get => _isReportOnly;
        set
        {
            _isReportOnly = value;
            if (value) _isSelected = false;
            OnPropertyChanged(); OnPropertyChanged(nameof(CanSelect)); OnPropertyChanged(nameof(IsSelected));
        }
    }
    private bool _isReportOnly;

    public bool CanSelect => !IsReportOnly;

    /// <summary>Bytes a clean can actually free: 0 for a report-only category.</summary>
    public long ReclaimableSize => IsReportOnly ? 0 : TotalSize;

    /// <summary>What to use instead, shown after the description of a report-only category.</summary>
    internal string ReportOnlyHint { get; set; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value && !IsReportOnly; OnPropertyChanged(); }
    }

    public string TotalSizeDisplay => Diagnostics.SizeFormatter.Format(TotalSize);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class JunkFile
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public bool IsDirectory { get; set; }
}

public static class JunkFilesCleaner
{
    private static readonly TimeSpan RecentThreshold = TimeSpan.FromHours(1);
    private static readonly TimeSpan LogAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan PrefetchAge = TimeSpan.FromDays(30);
    private static readonly TimeSpan InstallerPackageAge = TimeSpan.FromDays(14);
    private static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static readonly string SystemDrive = Path.GetPathRoot(WinDir)?.TrimEnd('\\') ?? @"C:";

    public static List<JunkCategory> ScanForJunk()
    {
        var categories = new List<JunkCategory>
        {
            // System + User Temp
            ScanSystemTemp(), ScanUserTemp(),
            // Browser caches
            ScanChromiumCaches(), ScanFirefoxCaches(),
            // Windows caches
            ScanWindowsUpdate(), ScanDeliveryOptimization(), ScanThumbnailCache(),
            ScanIconCache(), ScanFontCache(), ScanPrefetch(),
            // Logs & dumps
            ScanLogFiles(), ScanCrashDumps(), ScanWerReports(),
            // Installer cache
            ScanInstallerCache(),
            // Package Cache (orphaned installer caches)
            ScanPackageCache(),
            ScanWindowsInstallerOrphans(),
            // App-specific caches
            ScanAppCaches(),
            // Runtime caches
            ScanDotNetCaches(), ScanNuGetCache(),
            // Privacy
            ScanRecentItems(), ScanThumbsDb(),
        };

        categories.RemoveAll(c => c.Files.Count == 0);
        return SplitReportOnly(categories, SafetyGuard.IsJunkPathSafeToDelete);
    }

    internal const string ReportOnlyDescription = "Report only. DeepPurge doesn't delete from these locations.";

    /// <summary>
    /// Keeps every category honest about what a clean can do. Files the
    /// delete pass would refuse move into a report-only category, so they're
    /// still listed but can't be selected or counted as reclaimable.
    /// </summary>
    internal static List<JunkCategory> SplitReportOnly(List<JunkCategory> categories, Func<string, bool> deletable)
    {
        var result = new List<JunkCategory>(categories.Count);
        foreach (var cat in categories)
        {
            var blocked = cat.Files.Where(f => !deletable(f.Path)).ToList();
            if (blocked.Count == 0)
            {
                result.Add(cat);
                continue;
            }

            var hint = cat.ReportOnlyHint.Length > 0 ? cat.ReportOnlyHint : ReportOnlyDescription;
            if (blocked.Count == cat.Files.Count)
            {
                cat.Description = cat.Description.Length == 0 ? hint : $"{cat.Description.TrimEnd('.', ' ')}. {hint}";
                cat.IsReportOnly = true;
                result.Add(cat);
                continue;
            }

            cat.Files = cat.Files.Except(blocked).ToList();
            result.Add(cat);
            result.Add(new JunkCategory
            {
                Name = $"{cat.Name} (report only)",
                Description = hint,
                Files = blocked,
                IsReportOnly = true,
            });
        }
        return result;
    }

    /// <summary>Legacy signature kept for callers that don't need progress/dry-run.</summary>
    public static long DeleteJunk(IEnumerable<JunkCategory> categories)
        => DeleteJunkSafe(categories, DeleteOptions.Default, progress: null, ct: default).BytesFreed;

    /// <summary>
    /// Destructive pass with SafetyGuard enforcement, progress reporting,
    /// and dry-run support. Previously this lived in the view — see the v0.8
    /// follow-up. Always validates each item through <see cref="SafetyGuard"/>
    /// even though junk scanning only produces safe-parent paths; the guard
    /// is defense-in-depth against a future scanner that forgets to validate.
    /// </summary>
    public static DeleteSummary DeleteJunkSafe(
        IEnumerable<JunkCategory> categories,
        DeleteOptions options,
        IProgress<DeleteProgress>? progress,
        CancellationToken ct)
    {
        var all = categories
            .Where(c => c.IsSelected)
            .SelectMany(c => c.Files)
            .ToList();

        var executor = new DeletionExecutor();
        var results = new List<DeletionResult>(all.Count);

        for (int i = 0; i < all.Count; i++)
        {
            var file = all[i];
            var request = new DeletionRequest(
                file.Path,
                file.IsDirectory,
                file.Size,
                "junk-clean");

            void Skip(string reason)
            {
                var result = DeletionExecutor.Skipped(
                    request,
                    FormatSkippedReason(reason, file.Path));
                results.Add(result);
                progress?.Report(new DeleteProgress(
                    i + 1,
                    all.Count,
                    options.DryRun ? results.Where(r => r.IsPreview).Sum(r => r.SizeBytes) :
                        results.Where(r => r.IsConfirmed).Sum(r => r.SizeBytes),
                    file.Path,
                    Skipped: true));
            }

            if (ct.IsCancellationRequested)
            {
                results.Add(new DeletionResult(
                    file.Path,
                    DeletionOutcomeKind.Cancelled,
                    file.Size,
                    request.Operation,
                    "Cancellation requested."));
                break;
            }

            if (!SafetyGuard.IsJunkPathSafeToDelete(file.Path))
            {
                Skip("Unsafe path");
                continue;
            }

            if (options.MinAgeDays > 0 && IsTooRecent(file.Path, options.MinAgeDays))
            {
                Skip("Too recent");
                continue;
            }

            if (file.IsDirectory && Directory.Exists(file.Path) &&
                Safety.SafetyGuard.IsReparsePoint(file.Path))
            {
                Skip("Reparse point");
                continue;
            }

            var result = executor.Execute(request, options, ct);
            if (!result.IsConfirmed && !result.IsPreview)
            {
                var reason = result.Outcome == DeletionOutcomeKind.Skipped &&
                             result.Reason?.StartsWith("Missing", StringComparison.OrdinalIgnoreCase) == true
                    ? "Missing"
                    : result.Outcome == DeletionOutcomeKind.Failed
                        ? $"Delete failed: {result.Reason}"
                        : result.Reason ?? result.Outcome.ToString();
                result = result with
                {
                    Reason = FormatSkippedReason(reason, file.Path),
                };
            }
            results.Add(result);
            var bytes = options.DryRun
                ? results.Where(r => r.IsPreview).Sum(r => r.SizeBytes)
                : results.Where(r => r.IsConfirmed).Sum(r => r.SizeBytes);
            progress?.Report(new DeleteProgress(
                i + 1,
                all.Count,
                bytes,
                file.Path,
                Skipped: !result.IsConfirmed && !result.IsPreview));
        }

        return DeleteSummary.FromResults(results, options.DryRun);
    }

    // ─── SYSTEM TEMP ───
    private static JunkCategory ScanSystemTemp()
    {
        var winTemp = Path.Combine(WinDir, "Temp");
        var cat = new JunkCategory { Name = "System Temp Files", Description = winTemp };
        ScanTempDir(cat, winTemp);
        return cat;
    }

    private static JunkCategory ScanUserTemp()
    {
        var cat = new JunkCategory { Name = "User Temp Files", Description = "%TEMP% - installer residue, app scratch data" };
        ScanTempDir(cat, UserContext.Current.Temp);
        return cat;
    }

    private static void ScanTempDir(JunkCategory cat, string basePath)
    {
        if (!Directory.Exists(basePath)) return;
        var cutoff = DateTime.Now - RecentThreshold;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(basePath, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var di = new DirectoryInfo(dir);
                    if (di.LastWriteTime < cutoff)
                        cat.Files.Add(new JunkFile { Path = dir, Size = GetDirSize(dir), IsDirectory = true });
                }
                catch (Exception ex) { Log.Warn($"Temp dir scan failed for '{dir}': {ex.Message}"); }
            }
            foreach (var file in Directory.EnumerateFiles(basePath, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.LastWriteTime < cutoff)
                        cat.Files.Add(new JunkFile { Path = file, Size = fi.Length });
                }
                catch (Exception ex) { Log.Warn($"Temp file scan failed for '{file}': {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn($"Temp directory enumeration failed for '{basePath}': {ex.Message}"); }
    }

    // ─── CHROMIUM CACHES ───
    private static JunkCategory ScanChromiumCaches()
    {
        var cat = new JunkCategory
        {
            Name = "Browser Caches (Chromium)",
            Description = "Chrome, Edge, Brave, Opera, Vivaldi",
        };
        var local = UserContext.Current.LocalAppData;
        var roaming = UserContext.Current.RoamingAppData;

        var browsers = new (string Label, string BasePath)[]
        {
            ("Chrome",    Path.Combine(local, "Google", "Chrome", "User Data")),
            ("Edge",      Path.Combine(local, "Microsoft", "Edge", "User Data")),
            ("Brave",     Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data")),
            ("Opera",     Path.Combine(roaming, "Opera Software", "Opera Stable")),
            ("Opera GX",  Path.Combine(roaming, "Opera Software", "Opera GX Stable")),
            ("Vivaldi",   Path.Combine(local, "Vivaldi", "User Data")),
            ("Chromium",  Path.Combine(local, "Chromium", "User Data")),
        };

        var cacheSubs = new[]
        {
            "Cache", "Code Cache", "GPUCache", "DawnGraphiteCache", "DawnWebGPUCache",
            "Service Worker", "GrShaderCache", "ShaderCache", "blob_storage",
        };

        foreach (var (label, basePath) in browsers)
        {
            if (!Directory.Exists(basePath)) continue;
            try
            {
                var profiles = new List<string>();
                if (Directory.Exists(Path.Combine(basePath, "Default"))) profiles.Add(Path.Combine(basePath, "Default"));
                try { profiles.AddRange(Directory.GetDirectories(basePath, "Profile *")); } catch (Exception ex) { Log.Warn($"Chromium profile enumeration failed for '{basePath}': {ex.Message}"); }
                if (label.StartsWith("Opera", StringComparison.Ordinal) && profiles.Count == 0) profiles.Add(basePath);

                foreach (var profile in profiles)
                    foreach (var sub in cacheSubs)
                        AddDirIfExists(cat, Path.Combine(profile, sub));

                foreach (var sub in new[] { "ShaderCache", "GrShaderCache", "Safe Browsing" })
                    AddDirIfExists(cat, Path.Combine(basePath, sub));
            }
            catch (Exception ex) { Log.Warn($"Chromium cache scan failed for '{basePath}': {ex.Message}"); }
        }
        return cat;
    }

    // ─── FIREFOX CACHES ───
    private static JunkCategory ScanFirefoxCaches()
    {
        var cat = new JunkCategory
        {
            Name = "Browser Caches (Firefox)",
            Description = "Firefox cache2, startupCache, OfflineCache",
        };
        var roaming = Path.Combine(UserContext.Current.RoamingAppData,
            "Mozilla", "Firefox", "Profiles");
        var localFf = Path.Combine(UserContext.Current.LocalAppData,
            "Mozilla", "Firefox", "Profiles");

        try
        {
            if (Directory.Exists(roaming))
                foreach (var p in Directory.GetDirectories(roaming))
                    AddDirIfExists(cat, Path.Combine(p, "startupCache"));
        }
        catch (Exception ex) { Log.Warn($"Firefox roaming profile scan failed: {ex.Message}"); }

        try
        {
            if (Directory.Exists(localFf))
                foreach (var p in Directory.GetDirectories(localFf))
                    foreach (var sub in new[] { "cache2", "OfflineCache", "shader-cache" })
                        AddDirIfExists(cat, Path.Combine(p, sub));
        }
        catch (Exception ex) { Log.Warn($"Firefox local cache scan failed: {ex.Message}"); }

        return cat;
    }

    // ─── WINDOWS CACHES ───
    private static JunkCategory ScanWindowsUpdate()
    {
        var cat = new JunkCategory
        {
            Name = "Windows Update Cache",
            Description = "Downloaded update packages",
            IsSelected = false,
        };
        AddDirIfExists(cat, Path.Combine(WinDir, "SoftwareDistribution", "Download"));
        return cat;
    }

    private static JunkCategory ScanDeliveryOptimization()
    {
        var cat = new JunkCategory
        {
            Name = "Delivery Optimization Cache",
            Description = "P2P update delivery cache",
            ReportOnlyHint = "Report only. Clear it in Settings > System > Storage > Temporary files > Delivery Optimization Files.",
        };
        AddDirIfExists(cat, Path.Combine(WinDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"));
        return cat;
    }

    private static JunkCategory ScanThumbnailCache()
    {
        var cat = new JunkCategory { Name = "Thumbnail Cache", Description = "Explorer thumbnail and icon cache" };
        var exp = Path.Combine(UserContext.Current.LocalAppData,
            "Microsoft", "Windows", "Explorer");
        if (!Directory.Exists(exp)) return cat;
        try
        {
            foreach (var pattern in new[] { "thumbcache_*.db", "iconcache_*.db" })
                foreach (var file in Directory.GetFiles(exp, pattern))
                    AddFileIfExists(cat, file);
        }
        catch (Exception ex) { Log.Warn($"Thumbnail cache scan failed: {ex.Message}"); }
        return cat;
    }

    private static JunkCategory ScanIconCache()
    {
        var cat = new JunkCategory { Name = "Icon Cache", Description = "Windows icon cache" };
        AddFileIfExists(cat, Path.Combine(
            UserContext.Current.LocalAppData, "IconCache.db"));
        return cat;
    }

    private static JunkCategory ScanFontCache()
    {
        var cat = new JunkCategory
        {
            Name = "Font Cache",
            Description = "Windows font rendering cache",
            ReportOnlyHint = "Report only. The Windows Font Cache service keeps these files; use Rebuild Font Cache in Windows Repair.",
        };
        AddDirIfExists(cat, Path.Combine(WinDir, "ServiceProfiles", "LocalService", "AppData", "Local", "FontCache"));
        return cat;
    }

    private static JunkCategory ScanPrefetch()
    {
        var cat = new JunkCategory
        {
            Name = "Prefetch Files",
            Description = "App launch prefetch data (30+ days old)",
        };
        var prefetchDir = Path.Combine(WinDir, "Prefetch");
        if (!Directory.Exists(prefetchDir)) return cat;
        var cutoff = DateTime.Now - PrefetchAge;
        try
        {
            foreach (var f in Directory.GetFiles(prefetchDir, "*.pf"))
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.LastAccessTime < cutoff)
                        cat.Files.Add(new JunkFile { Path = f, Size = fi.Length });
                }
                catch (Exception ex) { Log.Warn($"Prefetch file scan failed for '{f}': {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn($"Prefetch directory scan failed: {ex.Message}"); }
        return cat;
    }

    // ─── LOGS & DUMPS ───
    private static JunkCategory ScanLogFiles()
    {
        var cat = new JunkCategory
        {
            Name = "Log Files",
            Description = "System, setup, and application logs (7+ days old)",
        };
        var cutoff = DateTime.Now - LogAge;
        var paths = new[] { Path.Combine(WinDir, "Logs"), Path.Combine(WinDir, "Panther"), Path.Combine(WinDir, "inf"), Path.Combine(WinDir, "Debug") };
        var exts = new[] { "*.log", "*.etl", "*.old" };

        foreach (var p in paths)
        {
            if (!Directory.Exists(p)) continue;
            foreach (var ext in exts)
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(p, ext, SearchOption.AllDirectories))
                    {
                        try
                        {
                            var fi = new FileInfo(f);
                            if (fi.LastWriteTime < cutoff)
                                cat.Files.Add(new JunkFile { Path = f, Size = fi.Length });
                        }
                        catch (Exception ex) { Log.Warn($"Log file scan failed for '{f}': {ex.Message}"); }
                    }
                }
                catch (Exception ex) { Log.Warn($"Log file enumeration failed for '{p}' with pattern '{ext}': {ex.Message}"); }
            }
        }

        // Windows Setup installer logs
        try
        {
            foreach (var f in Directory.EnumerateFiles(UserContext.Current.Temp, "dd_*.log"))
            {
                try { cat.Files.Add(new JunkFile { Path = f, Size = new FileInfo(f).Length }); }
                catch (Exception ex) { Log.Warn($"Installer log scan failed for '{f}': {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn($"Installer log enumeration failed: {ex.Message}"); }

        return cat;
    }

    private static JunkCategory ScanCrashDumps()
    {
        var cat = new JunkCategory
        {
            Name = "Crash Dumps",
            Description = "Application & kernel crash dump files",
        };
        AddDirFilesIfExists(cat,
            Path.Combine(UserContext.Current.LocalAppData, "CrashDumps"),
            "*.dmp");
        AddDirFilesIfExists(cat, Path.Combine(WinDir, "Minidump"), "*.dmp");
        AddFileIfExists(cat, Path.Combine(WinDir, "MEMORY.DMP"));
        AddDirIfExists(cat, Path.Combine(ProgramData, "Microsoft", "Windows", "WER", "ReportArchive"));
        return cat;
    }

    private static JunkCategory ScanWerReports()
    {
        var cat = new JunkCategory
        {
            Name = "Windows Error Reports",
            Description = "WER error reporting queue and history",
        };
        AddDirIfExists(cat, Path.Combine(ProgramData, "Microsoft", "Windows", "WER", "ReportQueue"));
        AddDirIfExists(cat, Path.Combine(UserContext.Current.LocalAppData,
            "Microsoft", "Windows", "WER", "ReportQueue"));
        AddDirIfExists(cat, Path.Combine(UserContext.Current.LocalAppData,
            "Microsoft", "Windows", "WER", "ReportArchive"));
        return cat;
    }

    // ─── INSTALLER CACHE ───
    private static JunkCategory ScanInstallerCache()
    {
        var cat = new JunkCategory
        {
            Name = "Previous Windows Installations",
            Description = "Windows.old and leftover $WINDOWS.~ upgrade folders",
            ReportOnlyHint = "Report only. Remove them with Windows' own cleanup in Settings > System > Storage > Temporary files.",
            IsSelected = false,
        };
        // ProgramData\Package Cache is never offered whole: Burn bundles
        // (Visual Studio, .NET SDKs, VC++ runtimes) need it to uninstall and
        // repair. The "Orphaned Package Cache" category lists the folders of
        // products that are gone.
        try
        {
            foreach (var dir in Directory.GetDirectories(SystemDrive + @"\", "$WINDOWS.~*"))
                cat.Files.Add(new JunkFile { Path = dir, Size = GetDirSize(dir), IsDirectory = true });
        }
        catch (Exception ex) { Log.Warn($"Old Windows installation scan failed: {ex.Message}"); }
        AddDirIfExists(cat, Path.Combine(SystemDrive, "Windows.old"));
        return cat;
    }

    private static JunkCategory ScanPackageCache()
    {
        var cat = new JunkCategory
        {
            Name = "Orphaned Package Cache",
            Description = "Installer caches for products that are no longer installed",
            ReportOnlyHint = "Report only. Bundle installers need these folders to repair and uninstall, so DeepPurge doesn't delete them.",
            IsSelected = false,
        };
        var cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Package Cache");
        if (!Directory.Exists(cacheRoot)) return cat;

        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Registry.InstalledProgramScanner.GetAllInstalledPrograms())
            {
                if (!string.IsNullOrEmpty(p.RegistryKeyName)) installed.Add(p.RegistryKeyName);
                if (!string.IsNullOrEmpty(p.DisplayName)) installed.Add(p.DisplayName);
            }
        }
        catch (Exception ex) { Log.Warn($"Installed program registry scan failed: {ex.Message}"); }

        try
        {
            foreach (var dir in Directory.GetDirectories(cacheRoot))
            {
                var name = Path.GetFileName(dir);
                if (installed.Any(i => name.Contains(i, StringComparison.OrdinalIgnoreCase))) continue;
                var size = GetDirSize(dir);
                if (size > 0)
                    cat.Files.Add(new JunkFile { Path = dir, Size = size, IsDirectory = true });
            }
        }
        catch (Exception ex) { Log.Warn($"Package cache directory scan failed: {ex.Message}"); }
        return cat;
    }

    private static JunkCategory ScanWindowsInstallerOrphans()
    {
        var cat = new JunkCategory
        {
            Name = "Orphaned Windows Installer Packages",
            Description = "MSI/MSP payloads in %WINDIR%\\Installer not referenced by active products",
            ReportOnlyHint = "Report only. Removing the wrong package breaks repairs, patches and uninstalls, so DeepPurge doesn't delete them.",
            IsSelected = false,
        };

        var installerDir = Path.Combine(WinDir, "Installer");
        if (!Directory.Exists(installerDir)) return cat;

        var referenced = GetReferencedWindowsInstallerPackages();
        var cutoff = DateTime.Now - InstallerPackageAge;

        try
        {
            foreach (var pattern in new[] { "*.msi", "*.msp" })
            {
                foreach (var file in Directory.EnumerateFiles(installerDir, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var full = Path.GetFullPath(file);
                        if (referenced.Contains(full)) continue;

                        var fi = new FileInfo(full);
                        if (fi.LastWriteTime > cutoff) continue;
                        cat.Files.Add(new JunkFile { Path = full, Size = fi.Length });
                    }
                    catch (Exception ex) { Log.Warn($"Windows Installer package scan failed for '{file}': {ex.Message}"); }
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Windows Installer orphan scan failed: {ex.Message}"); }

        return cat;
    }

    private static HashSet<string> GetReferencedWindowsInstallerPackages()
    {
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData");
            CollectLocalPackageValues(key, packages, depth: 0);
        }
        catch (Exception ex) { Log.Warn($"Windows Installer HKLM reference scan failed: {ex.Message}"); }

        try
        {
            using var key = UserContext.Current.Hive.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData");
            CollectLocalPackageValues(key, packages, depth: 0);
        }
        catch (Exception ex) { Log.Warn($"Windows Installer HKCU reference scan failed: {ex.Message}"); }

        return packages;
    }

    private static void CollectLocalPackageValues(
        global::Microsoft.Win32.RegistryKey? key,
        HashSet<string> packages,
        int depth)
    {
        if (key == null || depth > 10) return;

        try
        {
            if (key.GetValue("LocalPackage") is string localPackage &&
                IsWindowsInstallerPackage(localPackage))
            {
                packages.Add(Path.GetFullPath(localPackage));
            }
        }
        catch (Exception ex) { Log.Warn($"Windows Installer LocalPackage read failed: {ex.Message}"); }

        string[] subKeys;
        try { subKeys = key.GetSubKeyNames(); }
        catch (Exception ex)
        {
            Log.Warn($"Windows Installer subkey enumeration failed: {ex.Message}");
            return;
        }

        foreach (var subKeyName in subKeys)
        {
            try
            {
                using var subKey = key.OpenSubKey(subKeyName);
                CollectLocalPackageValues(subKey, packages, depth + 1);
            }
            catch (Exception ex) { Log.Warn($"Windows Installer subkey scan failed for '{subKeyName}': {ex.Message}"); }
        }
    }

    private static bool IsWindowsInstallerPackage(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".msp", StringComparison.OrdinalIgnoreCase);
    }

    // ─── APP CACHES ───
    internal static JunkCategory ScanAppCaches()
    {
        var cat = new JunkCategory
        {
            Name = "Application Caches",
            Description = "Discord, Steam, Spotify, Teams, VS Code, npm, pip caches",
        };
        var local = UserContext.Current.LocalAppData;
        var roaming = UserContext.Current.RoamingAppData;
        var cacheSubs = new[] { "Cache", "Code Cache", "GPUCache" };

        foreach (var sub in cacheSubs)
        {
            AddDirIfExists(cat, Path.Combine(roaming, "discord", sub));
            AddDirIfExists(cat, Path.Combine(roaming, "Slack", sub));
        }

        AddDirIfExists(cat, Path.Combine(local, "Spotify", "Data"));
        AddDirIfExists(cat, Path.Combine(local, "Spotify", "Storage"));
        AddDirIfExists(cat, Path.Combine(local, "Steam", "htmlcache"));

        foreach (var sub in new[] { "CachedData", "CachedExtensions", "CachedExtensionVSIXs", "GPUCache", "Code Cache" })
            AddDirIfExists(cat, Path.Combine(local, "Programs", "Microsoft VS Code", sub));
        AddDirIfExists(cat, Path.Combine(roaming, "Code", "Cache"));
        AddDirIfExists(cat, Path.Combine(roaming, "Code", "CachedData"));

        foreach (var sub in cacheSubs)
            AddDirIfExists(cat, Path.Combine(local, "Microsoft", "Teams", sub));

        // npm 7 and later cache under LocalAppData, older npm under AppData.
        foreach (var dir in RedirectedFolders.Resolve(
                     "npm_config_cache",
                     Path.Combine(local, "npm-cache"),
                     Path.Combine(roaming, "npm-cache")))
            AddDirIfExists(cat, dir);
        foreach (var dir in RedirectedFolders.Resolve("PIP_CACHE_DIR", Path.Combine(local, "pip", "cache")))
            AddDirIfExists(cat, dir);
        AddDirIfExists(cat, Path.Combine(local, "Adobe", "Acrobat", "DC", "Cache"));
        AddDirIfExists(cat, Path.Combine(roaming, "Zoom", "data"));

        return cat;
    }

    // ─── RUNTIME ───
    private static JunkCategory ScanDotNetCaches()
    {
        var cat = new JunkCategory
        {
            Name = ".NET / NGen Cache",
            Description = "CLR temporary ASP.NET files, HTTP cache",
        };
        AddDirIfExists(cat, Path.Combine(WinDir, "Microsoft.NET", "Framework", "v4.0.30319", "Temporary ASP.NET Files"));
        AddDirIfExists(cat, Path.Combine(WinDir, "Microsoft.NET", "Framework64", "v4.0.30319", "Temporary ASP.NET Files"));
        AddDirIfExists(cat, Path.Combine(
            UserContext.Current.LocalAppData,
            "Microsoft", "dotnet", "cache"));
        return cat;
    }

    internal static JunkCategory ScanNuGetCache()
    {
        var cat = new JunkCategory { Name = "NuGet / Package Cache", Description = "NuGet HTTP cache" };
        var local = UserContext.Current.LocalAppData;
        foreach (var dir in RedirectedFolders.Resolve("NUGET_HTTP_CACHE_PATH", Path.Combine(local, "NuGet", "v3-cache")))
            AddDirIfExists(cat, dir);
        foreach (var dir in RedirectedFolders.Resolve("NUGET_PLUGINS_CACHE_PATH", Path.Combine(local, "NuGet", "plugins-cache")))
            AddDirIfExists(cat, dir);
        return cat;
    }

    // ─── PRIVACY ───
    private static JunkCategory ScanRecentItems()
    {
        var cat = new JunkCategory
        {
            Name = "Recent Files List",
            Description = "Windows recent file history + jump lists",
            IsSelected = false,
        };
        var recentPath = UserContext.Current.Recent;
        if (!Directory.Exists(recentPath)) return cat;

        try { foreach (var f in Directory.GetFiles(recentPath, "*.lnk")) AddFileIfExists(cat, f); }
        catch (Exception ex) { Log.Warn($"Recent .lnk files scan failed: {ex.Message}"); }

        foreach (var sub in new[] { "AutomaticDestinations", "CustomDestinations" })
        {
            var p = Path.Combine(recentPath, sub);
            if (!Directory.Exists(p)) continue;
            try { foreach (var f in Directory.GetFiles(p)) AddFileIfExists(cat, f); }
            catch (Exception ex) { Log.Warn($"Recent jump list scan failed for '{p}': {ex.Message}"); }
        }
        return cat;
    }

    private static JunkCategory ScanThumbsDb()
    {
        var cat = new JunkCategory
        {
            Name = "Thumbs.db Files",
            Description = "Legacy thumbnail files scattered across user folders",
        };
        try
        {
            foreach (var f in Directory.EnumerateFiles(
                UserContext.Current.ProfilePath,
                "Thumbs.db", SearchOption.AllDirectories))
                AddFileIfExists(cat, f);
        }
        catch (Exception ex) { Log.Warn($"Thumbs.db scan failed: {ex.Message}"); }
        return cat;
    }

    // ─── HELPERS ───
    private static void AddDirIfExists(JunkCategory cat, string path)
    {
        if (!Directory.Exists(path)) return;
        try { cat.Files.Add(new JunkFile { Path = path, Size = GetDirSize(path), IsDirectory = true }); }
        catch (Exception ex) { Log.Warn($"Failed to add directory '{path}': {ex.Message}"); }
    }

    private static void AddFileIfExists(JunkCategory cat, string path)
    {
        if (!File.Exists(path)) return;
        try { cat.Files.Add(new JunkFile { Path = path, Size = new FileInfo(path).Length }); }
        catch (Exception ex) { Log.Warn($"Failed to add file '{path}': {ex.Message}"); }
    }

    private static void AddDirFilesIfExists(JunkCategory cat, string dir, string pattern)
    {
        if (!Directory.Exists(dir)) return;
        try { foreach (var f in Directory.GetFiles(dir, pattern)) AddFileIfExists(cat, f); }
        catch (Exception ex) { Log.Warn($"Failed to enumerate files in '{dir}' with pattern '{pattern}': {ex.Message}"); }
    }

    private static long GetDirSize(string path)
    {
        try
        {
            return new DirectoryInfo(path)
                .EnumerateFiles("*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                })
                .Sum(fi => { try { return fi.Length; } catch { return 0L; } });
        }
        catch { return 0; }
    }

    private static bool IsTooRecent(string path, int minAgeDays)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-minAgeDays);
            var lastWrite = File.GetLastWriteTimeUtc(path);
            return lastWrite > cutoff;
        }
        catch { return false; }
    }

    private static string FormatSkippedReason(string reason, string path)
        => PrivacyRedactor.RedactPaths($"{reason}: {path}");
}
