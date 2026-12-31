using System.Diagnostics;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Packages;

/// <param name="AtScanRoot">
/// True when the exe sits directly in a scan root (Downloads, Desktop, a
/// drive root). That folder isn't the app's own and must never be removed
/// with it.
/// </param>
public sealed record PortableApp(string Name, string ExePath, string Version, long SizeBytes, bool AtScanRoot = false);

public static class PortableAppScanner
{
    private const long MinExeBytes = 512 * 1024;

    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup", "install", "installer", "uninstall", "unins000", "unins001",
        "update", "updater", "helper", "crash_reporter", "crashreporter",
        "7zS", "7zFM", "elevate", "patcher",
    };

    public static List<PortableApp> Scan(ISet<string>? knownNames = null)
        => Scan(GetScanRoots(), knownNames);

    internal static List<PortableApp> Scan(IEnumerable<string> roots, ISet<string>? knownNames = null)
    {
        var known = knownNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<PortableApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootList = roots.ToList();
        var rootSet = new HashSet<string>(
            rootList.Select(r => Path.TrimEndingDirectorySeparator(r)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var root in rootList)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                ScanDirectory(root, results, known, seen, rootSet, depth: 0, maxDepth: 2);
            }
            catch (Exception ex) { Log.Warn($"Portable scan failed for '{root}': {ex.Message}"); }
        }

        return results;
    }

    public static void InjectIntoPrograms(IList<InstalledProgram> programs, List<PortableApp> portables)
    {
        var existing = new HashSet<string>(
            programs.Select(p => p.DisplayName),
            StringComparer.OrdinalIgnoreCase);

        foreach (var app in portables)
        {
            if (existing.Contains(app.Name)) continue;
            var program = new InstalledProgram
            {
                DisplayName = app.Name,
                DisplayVersion = app.Version,
                // A scan root such as Downloads is not the app's folder, so it
                // never becomes the install location (leftover scans and the
                // ownership gate would treat everything in it as the app's).
                InstallLocation = app.AtScanRoot ? "" : Path.GetDirectoryName(app.ExePath) ?? "",
                PortableExePath = app.ExePath,
                PortableExeOnly = app.AtScanRoot,
                Publisher = "Portable",
                Source = RegistrySource.Portable,
                PackageManager = "portable",
                ActualSizeBytes = app.SizeBytes,
            };
            RemovalCapabilityInspector.Populate(program);
            programs.Add(program);
            existing.Add(app.Name);
        }
    }

    private static void ScanDirectory(string dir, List<PortableApp> results,
        ISet<string> knownNames, ISet<string> seen, ISet<string> rootSet, int depth, int maxDepth)
    {
        if (depth > maxDepth) return;
        var sharedFolder = depth == 0 || IsKnownFolder(dir);

        try
        {
            foreach (var exe in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var fi = new FileInfo(exe);
                    if (fi.Length < MinExeBytes) continue;

                    var baseName = Path.GetFileNameWithoutExtension(exe);
                    if (IgnoredNames.Contains(baseName)) continue;
                    if (knownNames.Contains(baseName)) continue;
                    if (!seen.Add(baseName)) continue;

                    var version = GetFileVersion(exe);
                    var folderSize = sharedFolder
                        ? fi.Length
                        : GetDirectorySize(Path.GetDirectoryName(exe)!);

                    results.Add(new PortableApp(baseName, exe, version, folderSize, AtScanRoot: sharedFolder));
                }
                catch (Exception ex) { Log.Warn($"Portable exe check '{exe}': {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn($"Portable dir enum '{dir}': {ex.Message}"); }

        if (depth >= maxDepth) return;
        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0) continue;
                    // Another scan root (E:\PortableApps under E:\) is scanned
                    // on its own, at depth 0.
                    if (rootSet.Contains(Path.TrimEndingDirectorySeparator(subDir))) continue;
                    ScanDirectory(subDir, results, knownNames, seen, rootSet, depth + 1, maxDepth);
                }
                catch { /* skip inaccessible subdirs */ }
            }
        }
        catch { /* skip inaccessible parent */ }
    }

    private static bool IsKnownFolder(string dir)
    {
        try { return KnownFolders.IsKnownFolder(SafetyGuard.NormalizePath(dir)); }
        catch { return false; }
    }

    private static IEnumerable<string> GetScanRoots()
    {
        // The desktop user's folders, not the elevated account's, with
        // redirection (OneDrive, a moved Downloads) applied.
        var userProfile = UserIdentity.RealProfilePath;
        if (string.IsNullOrWhiteSpace(userProfile))
            userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var systemDrive = Path.GetPathRoot(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows))?.TrimEnd('\\') ?? "C:";

        yield return Path.Combine(systemDrive, "PortableApps");
        yield return Path.Combine(userProfile, "PortableApps");
        yield return KnownFolders.RealDesktop;
        yield return KnownFolders.RealDownloads;

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Removable || !drive.IsReady) continue;
            yield return drive.RootDirectory.FullName;
            var paDir = Path.Combine(drive.RootDirectory.FullName, "PortableApps");
            if (Directory.Exists(paDir)) yield return paDir;
        }
    }

    private static string GetFileVersion(string path)
    {
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            return !string.IsNullOrEmpty(vi.FileVersion) ? vi.FileVersion : "";
        }
        catch { return ""; }
    }

    private static long GetDirectorySize(string path)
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
}
