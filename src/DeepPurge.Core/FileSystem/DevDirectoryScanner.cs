using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.FileSystem;

public record DevDirectory(string Path, string Type, long SizeBytes, bool IsSelected);

/// <summary>
/// Finds build and dependency folders that belong to a real project. A folder
/// is listed only when the project file that produces it sits beside it (or,
/// for virtual environments, inside it), so a plain <c>Documents\build</c> or
/// <c>env</c> folder is never offered. Nothing is selected by default.
/// </summary>
public static class DevDirectoryScanner
{
    // Folder name -> files of which at least one must sit next to it.
    private static readonly Dictionary<string, string[]> SiblingMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["node_modules"] = new[] { "package.json" },
        [".next"] = new[] { "package.json" },
        ["dist"] = new[] { "package.json" },
        ["target"] = new[] { "Cargo.toml", "pom.xml" },
        [".gradle"] = new[] { "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts" },
        ["build"] = new[]
        {
            "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts",
            "package.json", "pyproject.toml", "CMakeLists.txt",
        },
        ["bin"] = new[] { "*.csproj", "*.fsproj", "*.vbproj" },
        ["obj"] = new[] { "*.csproj", "*.fsproj", "*.vbproj" },
    };

    // Python creates these itself and they hold only caches.
    private static readonly HashSet<string> SelfDescribingCaches = new(StringComparer.OrdinalIgnoreCase)
    {
        "__pycache__", ".pytest_cache",
    };

    private static readonly HashSet<string> VirtualEnvNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "venv", ".venv", "env",
    };

    public static List<DevDirectory> Scan(string root, CancellationToken ct = default)
    {
        var results = new List<DevDirectory>();
        if (!Directory.Exists(root)) return results;

        ScanRecursive(root, results, ct, depth: 0, maxDepth: 12);
        return results.OrderByDescending(d => d.SizeBytes).ToList();
    }

    public static DeleteSummary Delete(IEnumerable<DevDirectory> directories, DeleteOptions options,
        IProgress<DeleteProgress>? progress = null, CancellationToken ct = default)
    {
        var selected = directories.Where(d => d.IsSelected).ToList();
        var executor = new DeletionExecutor();
        var results = new List<DeletionResult>(selected.Count);

        for (int i = 0; i < selected.Count; i++)
        {
            var dir = selected[i];
            var request = new DeletionRequest(
                dir.Path,
                IsDirectory: true,
                ExpectedSizeBytes: dir.SizeBytes,
                Operation: "dev-clean");

            if (ct.IsCancellationRequested)
            {
                results.Add(new DeletionResult(
                    dir.Path,
                    DeletionOutcomeKind.Cancelled,
                    dir.SizeBytes,
                    request.Operation,
                    "Cancellation requested."));
                break;
            }

            if (!SafetyGuard.IsPathSafeToDelete(dir.Path))
            {
                results.Add(DeletionExecutor.Skipped(request, "The path is protected or invalid."));
                progress?.Report(new DeleteProgress(
                    i + 1,
                    selected.Count,
                    CurrentBytes(results, options.DryRun),
                    dir.Path,
                    true));
                continue;
            }

            if (Directory.Exists(dir.Path) && SafetyGuard.IsReparsePoint(dir.Path))
            {
                results.Add(DeletionExecutor.Skipped(request, "Reparse point."));
                progress?.Report(new DeleteProgress(
                    i + 1,
                    selected.Count,
                    CurrentBytes(results, options.DryRun),
                    dir.Path,
                    true));
                continue;
            }

            var result = executor.Execute(request, options, ct);
            results.Add(result);
            progress?.Report(new DeleteProgress(
                i + 1,
                selected.Count,
                CurrentBytes(results, options.DryRun),
                dir.Path,
                !result.IsConfirmed && !result.IsPreview));
        }

        var summary = DeleteSummary.FromResults(results, options.DryRun);
        if (!options.DryRun && summary.ItemsConfirmed > 0)
            ActivityLog.Record("dev-clean", $"Removed {summary.ItemsConfirmed} dev directories", summary.BytesConfirmed, summary.ItemsConfirmed);

        return summary;
    }

    private static long CurrentBytes(
        IReadOnlyList<DeletionResult> results,
        bool dryRun)
        => dryRun
            ? results.Where(r => r.IsPreview).Sum(r => r.SizeBytes)
            : results.Where(r => r.IsConfirmed).Sum(r => r.SizeBytes);

    private static void ScanRecursive(string dir, List<DevDirectory> results, CancellationToken ct, int depth, int maxDepth)
    {
        if (depth > maxDepth) return;
        ct.ThrowIfCancellationRequested();

        try
        {
            // Top level only: SafeEnumerateDirectories walks the whole tree,
            // which would check markers against the wrong parent and list
            // nested folders more than once.
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly))
            {
                if (SafetyGuard.IsReparsePoint(sub)) continue;
                var name = Path.GetFileName(sub);
                var candidate = ResolveCandidate(dir, sub, name);
                if (candidate != null)
                {
                    var size = ComputeSize(candidate, ct);
                    if (size > 0)
                        results.Add(new DevDirectory(candidate, name, size, IsSelected: false));
                    continue;
                }

                // A name we know but whose marker is missing (a plain
                // Documents\build folder) is ordinary user data: look inside
                // it like any other folder. A stray node_modules is the one
                // exception, since every package inside it looks like a project.
                if (!string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase))
                    ScanRecursive(sub, results, ct, depth + 1, maxDepth);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Warn($"Dev directory scan failed in '{dir}': {ex.Message}"); }
    }

    /// <summary>
    /// Returns the folder to list for <paramref name="sub"/>, or null when it
    /// isn't a recognized project artifact.
    /// </summary>
    private static string? ResolveCandidate(string parentDir, string sub, string name)
    {
        if (SelfDescribingCaches.Contains(name)) return sub;

        if (VirtualEnvNames.Contains(name))
            return File.Exists(Path.Combine(sub, "pyvenv.cfg")) ? sub : null;

        if (string.Equals(name, ".m2", StringComparison.OrdinalIgnoreCase))
        {
            // Only a user profile's Maven repository cache, never the whole
            // .m2 folder (it holds settings.xml and credentials).
            var repository = Path.Combine(sub, "repository");
            return IsUserProfileRoot(parentDir) && Directory.Exists(repository) ? repository : null;
        }

        if (SiblingMarkers.TryGetValue(name, out var markers) && HasAnyMarker(parentDir, markers))
            return sub;

        return null;
    }

    private static bool HasAnyMarker(string parentDir, string[] markers)
    {
        try
        {
            foreach (var marker in markers)
            {
                if (marker.Contains('*'))
                {
                    if (Directory.EnumerateFiles(parentDir, marker).Any()) return true;
                }
                else if (File.Exists(Path.Combine(parentDir, marker)))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Project marker check failed in '{parentDir}': {ex.Message}"); }
        return false;
    }

    private static bool IsUserProfileRoot(string dir)
    {
        var profilesRoot = Path.GetDirectoryName(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd(Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        return !string.IsNullOrEmpty(profilesRoot) &&
               string.Equals(parent, profilesRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static long ComputeSize(string dir, CancellationToken ct)
    {
        long total = 0;
        try
        {
            foreach (var file in SafetyGuard.SafeEnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                try { total += new FileInfo(file).Length; }
                catch (Exception ex) { Log.Warn($"File size read failed for '{file}': {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Warn($"Size computation failed for '{dir}': {ex.Message}"); }
        return total;
    }
}
