using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;
using System.ComponentModel;

namespace DeepPurge.Core.Cleaning;

public sealed class SlimmableComponent : INotifyPropertyChanged
{
    private bool _isSelected;

    public SlimmableComponent(
        string name,
        string description,
        string category,
        string path,
        long sizeBytes,
        bool isSelected,
        bool isReportOnly = false)
    {
        Name = name;
        Description = description;
        Category = category;
        Path = path;
        SizeBytes = sizeBytes;
        IsReportOnly = isReportOnly;
        _isSelected = isSelected && !isReportOnly;
    }

    public string Name { get; }
    public string Description { get; }
    public string Category { get; }
    public string Path { get; }
    public long SizeBytes { get; }

    /// <summary>
    /// Shown so the user knows where the space goes, but never removable
    /// (for example the Windows Installer patch cache).
    /// </summary>
    public bool IsReportOnly { get; }

    public bool CanRemove => !IsReportOnly;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value && IsReportOnly) value = false;
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed record SlimCandidate(
    string Name,
    string Description,
    string Category,
    string Path,
    bool ReportOnly = false);

public static class SystemSlimmer
{
    /// <summary>Only files older than this are listed or removed.</summary>
    public const int MinAgeDays = 7;

    private static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    private static DateTime DefaultCutoffUtc => DateTime.UtcNow - TimeSpan.FromDays(MinAgeDays);

    public static List<SlimmableComponent> Scan() => Scan(DefaultCandidates(), DefaultCutoffUtc);

    // Nothing here is preselected. Public library folders (shared Music,
    // Videos, Pictures) and SystemApps packages are users' data or parts of
    // Windows, so they are not offered at all.
    internal static IReadOnlyList<SlimCandidate> DefaultCandidates() => new[]
    {
        new SlimCandidate("Windows Wallpapers", "Sample wallpapers shipped with Windows", "Media",
            Path.Combine(WinDir, "Web", "Wallpaper")),
        new SlimCandidate("Windows Screen Savers", "Legacy screen saver files", "Media",
            Path.Combine(WinDir, "Web", "Screen")),
        new SlimCandidate("Windows Help Files", "CHM/HLP help files (rarely used)", "System",
            Path.Combine(WinDir, "Help")),
        new SlimCandidate("Installer Patch Cache ($PatchCache$)",
            "Report only: Windows Installer needs these files to remove or repair patches", "System",
            Path.Combine(WinDir, "Installer", "$PatchCache$"), ReportOnly: true),
        new SlimCandidate("Delivery Optimization Cache", "Windows Update peer-to-peer cache", "System",
            Path.Combine(WinDir, "SoftwareDistribution", "DeliveryOptimization")),
        new SlimCandidate("Windows Update Download Cache", "Downloaded but applied update packages", "System",
            Path.Combine(WinDir, "SoftwareDistribution", "Download")),
        new SlimCandidate("Windows.old", "Previous Windows installation backup", "System",
            Path.Combine(Path.GetPathRoot(WinDir)?.TrimEnd('\\') ?? "C:", "Windows.old")),
        new SlimCandidate("Windows Error Reports", "Queued and archived WER crash reports", "System",
            Path.Combine(ProgramData, "Microsoft", "Windows", "WER")),
        new SlimCandidate("Font Cache", "Cached font rendering data (rebuilds on demand)", "System",
            Path.Combine(WinDir, "ServiceProfiles", "LocalService", "AppData", "Local", "FontCache")),
        new SlimCandidate("Windows Logs", "System log files", "Logs", Path.Combine(WinDir, "Logs")),
        new SlimCandidate("Windows Setup Logs", "Setup and upgrade logs", "Logs", Path.Combine(WinDir, "Panther")),
        new SlimCandidate("Windows Debug Logs", "Debug logs", "Logs", Path.Combine(WinDir, "Debug")),
    };

    internal static List<SlimmableComponent> Scan(IEnumerable<SlimCandidate> candidates, DateTime cutoffUtc)
    {
        var items = new List<SlimmableComponent>();
        foreach (var c in candidates)
        {
            try
            {
                if (!Directory.Exists(c.Path) || SafetyGuard.IsReparsePoint(c.Path)) continue;

                // A folder SafetyGuard will always refuse is not offered as removable.
                if (!c.ReportOnly && !SafetyGuard.IsPathSafeToDelete(c.Path)) continue;

                var size = c.ReportOnly
                    ? EnumerateFiles(c.Path).Sum(SafeLength)
                    : EligibleFiles(c.Path, cutoffUtc).Sum(SafeLength);
                if (size <= 0) continue;

                var description = c.ReportOnly
                    ? c.Description
                    : $"{c.Description}. Files older than {MinAgeDays} days.";
                items.Add(new SlimmableComponent(
                    c.Name, description, c.Category, c.Path, size,
                    isSelected: false, isReportOnly: c.ReportOnly));
            }
            catch (Exception ex) { Log.Warn($"System slimming scan failed for '{c.Name}': {ex.Message}"); }
        }
        return items;
    }

    public static DeleteSummary Delete(IEnumerable<SlimmableComponent> components, DeleteOptions options,
        IProgress<DeleteProgress>? progress = null, CancellationToken ct = default)
        => Delete(components, options, DefaultCutoffUtc, progress, ct);

    /// <summary>
    /// Removes the files older than <paramref name="cutoffUtc"/> under each
    /// selected component, one file at a time through
    /// <see cref="DeletionExecutor"/>. Folders themselves are left in place,
    /// and report-only components are never touched.
    /// </summary>
    internal static DeleteSummary Delete(IEnumerable<SlimmableComponent> components, DeleteOptions options,
        DateTime cutoffUtc, IProgress<DeleteProgress>? progress = null, CancellationToken ct = default)
    {
        var selected = components.Where(c => c.IsSelected && !c.IsReportOnly).ToList();
        var executor = new DeletionExecutor();
        var results = new List<DeletionResult>();

        for (int i = 0; i < selected.Count; i++)
        {
            var comp = selected[i];
            var rootRequest = new DeletionRequest(comp.Path, IsDirectory: true, comp.SizeBytes, "system-slim");

            if (ct.IsCancellationRequested)
            {
                results.Add(new DeletionResult(
                    comp.Path,
                    DeletionOutcomeKind.Cancelled,
                    comp.SizeBytes,
                    rootRequest.Operation,
                    "Cancellation requested."));
                break;
            }

            if (!SafetyGuard.IsPathSafeToDelete(comp.Path))
            {
                results.Add(DeletionExecutor.Skipped(rootRequest, "The path is protected or invalid."));
                Report(progress, i + 1, selected.Count, results, options.DryRun, comp.Path, failed: true);
                continue;
            }

            if (Directory.Exists(comp.Path) && SafetyGuard.IsReparsePoint(comp.Path))
            {
                results.Add(DeletionExecutor.Skipped(rootRequest, "Reparse point."));
                Report(progress, i + 1, selected.Count, results, options.DryRun, comp.Path, failed: true);
                continue;
            }

            var anyFailed = false;
            foreach (var file in EligibleFiles(comp.Path, cutoffUtc))
            {
                if (ct.IsCancellationRequested) break;
                var request = new DeletionRequest(
                    file.FullName,
                    IsDirectory: false,
                    ExpectedSizeBytes: SafeLength(file),
                    Operation: "system-slim",
                    ExpectedLastWriteUtcTicks: file.LastWriteTimeUtc.Ticks);
                var result = executor.Execute(request, options, ct);
                results.Add(result);
                anyFailed |= !result.IsConfirmed && !result.IsPreview;
            }

            Report(progress, i + 1, selected.Count, results, options.DryRun, comp.Path, anyFailed);
        }

        var summary = DeleteSummary.FromResults(results, options.DryRun);
        if (!options.DryRun && summary.ItemsConfirmed > 0)
            ActivityLog.Record("slim", $"Removed {summary.ItemsConfirmed} files from Windows components", summary.BytesConfirmed, summary.ItemsConfirmed);

        return summary;
    }

    private static void Report(IProgress<DeleteProgress>? progress, int done, int total,
        IReadOnlyList<DeletionResult> results, bool dryRun, string path, bool failed)
        => progress?.Report(new DeleteProgress(done, total, CurrentBytes(results, dryRun), path, failed));

    private static long CurrentBytes(
        IReadOnlyList<DeletionResult> results,
        bool dryRun)
        => dryRun
            ? results.Where(r => r.IsPreview).Sum(r => r.SizeBytes)
            : results.Where(r => r.IsConfirmed).Sum(r => r.SizeBytes);

    private static IEnumerable<FileInfo> EligibleFiles(string root, DateTime cutoffUtc)
        => EnumerateFiles(root).Where(f =>
        {
            try { return f.LastWriteTimeUtc < cutoffUtc; }
            catch { return false; }
        });

    private static IEnumerable<FileInfo> EnumerateFiles(string root)
    {
        try
        {
            return new DirectoryInfo(root)
                .EnumerateFiles("*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                })
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"System slimming enumeration failed for '{root}': {ex.Message}");
            return Array.Empty<FileInfo>();
        }
    }

    private static long SafeLength(FileInfo f)
    {
        try { return f.Length; }
        catch { return 0L; }
    }
}
