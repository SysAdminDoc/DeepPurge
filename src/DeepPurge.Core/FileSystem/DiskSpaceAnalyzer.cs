using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.FileSystem;

public class DiskFolderInfo
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    public int FolderCount { get; set; }
    public double Percentage { get; set; }
    public string SizeDisplay => SizeFormat.Format(SizeBytes);
    public string PercentageDisplay => $"{Percentage:F1}%";
}

public class LargeFileInfo : INotifyPropertyChanged
{
    private bool _isSelected;

    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Extension { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime LastModified { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public string SizeDisplay => SizeFormat.Format(SizeBytes);
    public string LastModifiedDisplay => LastModified.ToString("yyyy-MM-dd");

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal static class SizeFormat
{
    public static string Format(long b)
    {
        if (b < 0) b = 0;
        if (b < 1024) return $"{b} B";
        double k = b / 1024.0;
        if (k < 1024) return $"{k:F0} KB";
        double m = k / 1024.0;
        return m < 1024 ? $"{m:F1} MB" : $"{m / 1024.0:F2} GB";
    }
}

public static class DiskSpaceAnalyzer
{
    public static List<DiskFolderInfo> AnalyzeFolder(string rootPath, int maxDepth = 1)
    {
        var results = new List<DiskFolderInfo>();
        if (!Directory.Exists(rootPath)) return results;

        try
        {
            long totalSize = 0;
            foreach (var dir in Directory.GetDirectories(rootPath))
            {
                // A junction or symlink points at space counted somewhere else.
                if (SafetyGuard.IsReparsePoint(dir)) continue;
                try
                {
                    var info = GetFolderInfo(dir, maxDepth - 1);
                    results.Add(info);
                    totalSize += info.SizeBytes;
                }
                catch (Exception ex) { Log.Warn($"Failed to analyze subdirectory '{dir}': {ex.Message}"); }
            }

            // Also count files in root
            long rootFiles = 0;
            int rootFileCount = 0;
            foreach (var f in Directory.GetFiles(rootPath))
            {
                try { rootFiles += new FileInfo(f).Length; rootFileCount++; } catch (Exception ex) { Log.Warn($"Failed to read file size for '{f}': {ex.Message}"); }
            }
            if (rootFileCount > 0)
            {
                results.Add(new DiskFolderInfo
                {
                    Path = rootPath, Name = "(files in root)",
                    SizeBytes = rootFiles, FileCount = rootFileCount,
                });
                totalSize += rootFiles;
            }

            // Calculate percentages
            if (totalSize > 0)
                foreach (var r in results)
                    r.Percentage = r.SizeBytes * 100.0 / totalSize;
        }
        catch (Exception ex) { Log.Warn($"Failed to analyze folder '{rootPath}': {ex.Message}"); }

        return results.OrderByDescending(r => r.SizeBytes).ToList();
    }

    public static List<LargeFileInfo> FindLargeFiles(string rootPath, long minSizeBytes = 50 * 1024 * 1024, int maxResults = 200)
    {
        var results = new List<LargeFileInfo>();
        if (!Directory.Exists(rootPath)) return results;

        try
        {
            ScanForLargeFiles(rootPath, minSizeBytes, results, maxResults, 0);
        }
        catch (Exception ex) { Log.Warn($"Failed to scan for large files in '{rootPath}': {ex.Message}"); }

        return results.OrderByDescending(f => f.SizeBytes).Take(maxResults).ToList();
    }

    public static List<DiskFolderInfo> GetDriveOverview()
    {
        var results = new List<DiskFolderInfo>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
        {
            results.Add(new DiskFolderInfo
            {
                Path = drive.RootDirectory.FullName,
                Name = $"{drive.Name} ({drive.VolumeLabel})",
                SizeBytes = drive.TotalSize - drive.TotalFreeSpace,
                FileCount = 0,
                Percentage = (drive.TotalSize - drive.TotalFreeSpace) * 100.0 / drive.TotalSize,
            });
        }
        return results;
    }

    private static DiskFolderInfo GetFolderInfo(string path, int depth)
    {
        var info = new DiskFolderInfo
        {
            Path = path,
            Name = Path.GetFileName(path),
        };

        try
        {
            var dirInfo = new DirectoryInfo(path);
            foreach (var f in dirInfo.EnumerateFiles("*", new EnumerationOptions
                { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 10, AttributesToSkip = SkipWhileWalking }))
            {
                try
                {
                    info.SizeBytes += f.Length;
                    info.FileCount++;
                }
                catch (Exception ex) { Log.Warn($"Failed to read file length in '{path}': {ex.Message}"); }
            }

            info.FolderCount = dirInfo.EnumerateDirectories("*", new EnumerationOptions
                { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 10, AttributesToSkip = SkipWhileWalking }).Count();
        }
        catch (Exception ex) { Log.Warn($"Failed to enumerate folder '{path}': {ex.Message}"); }

        return info;
    }

    /// <summary>The defaults (hidden and system) plus reparse points, so a junction isn't walked.</summary>
    private const FileAttributes SkipWhileWalking =
        FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;

    private static void ScanForLargeFiles(string path, long minSize, List<LargeFileInfo> results, int max, int depth)
    {
        if (depth > 10 || results.Count >= max) return;

        try
        {
            foreach (var f in Directory.GetFiles(path))
            {
                if (results.Count >= max) return;
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.Length >= minSize)
                    {
                        results.Add(new LargeFileInfo
                        {
                            Path = f,
                            Name = fi.Name,
                            Extension = fi.Extension.ToLowerInvariant(),
                            SizeBytes = fi.Length,
                            LastModified = fi.LastWriteTime,
                        });
                    }
                }
                catch (Exception ex) { Log.Warn($"Failed to read file info for '{f}': {ex.Message}"); }
            }

            foreach (var d in Directory.GetDirectories(path))
            {
                if (results.Count >= max) return;
                var dirName = Path.GetFileName(d);
                if (dirName.StartsWith('.') || dirName == "$Recycle.Bin" || dirName == "System Volume Information")
                    continue;
                // Following a junction would list files that live outside this folder,
                // and removing one through the junction deletes the real file.
                if (SafetyGuard.IsReparsePoint(d)) continue;
                ScanForLargeFiles(d, minSize, results, max, depth + 1);
            }
        }
        catch (Exception ex) { Log.Warn($"Failed to scan directory '{path}': {ex.Message}"); }
    }
}
