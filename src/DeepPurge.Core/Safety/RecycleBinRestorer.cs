using System.Security.Principal;
using System.Text;
using DeepPurge.Core.App;

namespace DeepPurge.Core.Safety;

/// <summary>
/// Puts recycled items back from the Recycle Bin of the account DeepPurge
/// runs as. Under Administrator Protection that is the elevated account,
/// whose bin the person at the desktop can't open, so Deletion Recovery
/// does the restore instead of sending them to look for it.
/// </summary>
public static class RecycleBinRestorer
{
    /// <summary>Where recycled files go, worded for status text.</summary>
    public static string BinDescription => UserContext.Current.IsProcessUser
        ? "the Recycle Bin"
        : "the Recycle Bin of DeepPurge's administrator account (Deletion Recovery puts them back)";

    /// <summary>
    /// How far a Recycle Bin record's deletion time may sit from the time
    /// Deletion Recovery recorded for that delete. Records are written right
    /// after each recycle, so a real match is seconds apart.
    /// </summary>
    internal static readonly TimeSpan DeletionTimeTolerance = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Restores a recycled item whose original path is <paramref name="originalPath"/>.
    /// With <paramref name="deletedUtc"/> it takes only the copy recycled at that
    /// time (the closest within <see cref="DeletionTimeTolerance"/>), so a newer
    /// copy of the same path never comes back in its place; without it, the
    /// newest copy. Refuses when something already exists there or the
    /// destination folder runs through a reparse point.
    /// </summary>
    public static RecycleRestoreOutcome TryRestore(string originalPath, DateTime? deletedUtc, out string reason)
        => TryRestore(originalPath, BinFolderFor(originalPath), out reason, deletedUtc);

    /// <summary>
    /// True when a recycled item with this original path is still in the bin
    /// (recycled at <paramref name="deletedUtc"/>, when given).
    /// </summary>
    public static bool IsInRecycleBin(string originalPath, DateTime? deletedUtc = null)
        => BinFolderFor(originalPath) is { } bin && Directory.Exists(bin) && FindItem(bin, originalPath, deletedUtc) is not null;

    internal static string? BinFolderFor(string originalPath)
    {
        var root = Path.GetPathRoot(originalPath);
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(sid)) return null;
        return Path.Combine(root, "$Recycle.Bin", sid);
    }

    internal static RecycleRestoreOutcome TryRestore(
        string originalPath,
        string? binFolder,
        out string reason,
        DateTime? deletedUtc = null)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(originalPath) || !Path.IsPathFullyQualified(originalPath))
        {
            reason = "The recorded path isn't a full path.";
            return RecycleRestoreOutcome.NotFound;
        }
        var item = binFolder is not null && Directory.Exists(binFolder) ? FindItem(binFolder, originalPath, deletedUtc) : null;
        if (item is null)
        {
            reason = deletedUtc is null
                ? "It isn't in the Recycle Bin anymore."
                : "The copy recycled by that delete isn't in the Recycle Bin anymore.";
            return RecycleRestoreOutcome.NotFound;
        }
        if (File.Exists(originalPath) || Directory.Exists(originalPath))
        {
            reason = "Something already exists at that path.";
            return RecycleRestoreOutcome.Refused;
        }

        var parent = Path.GetDirectoryName(originalPath);
        if (string.IsNullOrEmpty(parent))
        {
            reason = "The recorded path has no parent folder.";
            return RecycleRestoreOutcome.Refused;
        }
        if (FirstReparsePointOnPath(parent) is { } reparse)
        {
            reason = $"The destination runs through a link or junction ({reparse}), so it wasn't restored.";
            return RecycleRestoreOutcome.Refused;
        }

        try
        {
            Directory.CreateDirectory(parent);
            if (Directory.Exists(item.Value.DataPath))
                Directory.Move(item.Value.DataPath, originalPath);
            else
                File.Move(item.Value.DataPath, originalPath);
            // The $I record now points at nothing; drop it so the bin stops listing the item.
            if (!HandleBoundFileOperations.DeleteFileWithinScope(item.Value.InfoPath, binFolder!, out var recordReason))
                Diagnostics.Log.Warn($"Restored {originalPath}, but its Recycle Bin record stayed: {recordReason}");
            return RecycleRestoreOutcome.Restored;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = ex.Message;
            return RecycleRestoreOutcome.Refused;
        }
    }

    private static (string InfoPath, string DataPath)? FindItem(string binFolder, string originalPath, DateTime? deletedUtc)
    {
        (string InfoPath, string DataPath, DateTime Deleted)? best = null;
        // Manifest times are written as UTC; an Unspecified kind is UTC too, never local.
        DateTime? target = deletedUtc is not { } t ? null
            : t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime();
        foreach (var info in Directory.EnumerateFiles(binFolder, "$I*"))
        {
            byte[] bytes;
            try
            {
                if (new FileInfo(info).Length > 64 * 1024) continue;
                bytes = File.ReadAllBytes(info);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            if (ParseInfoFile(bytes) is not { } parsed) continue;
            if (!string.Equals(Path.GetFullPath(parsed.OriginalPath), Path.GetFullPath(originalPath),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var name = Path.GetFileName(info);
            var data = Path.Combine(binFolder, "$R" + name[2..]);
            if (!File.Exists(data) && !Directory.Exists(data)) continue;
            if (target is { } wanted)
            {
                var gap = (parsed.DeletedUtc - wanted).Duration();
                if (gap > DeletionTimeTolerance) continue;
                if (best is null || gap < (best.Value.Deleted - wanted).Duration())
                    best = (info, data, parsed.DeletedUtc);
            }
            else if (best is null || parsed.DeletedUtc > best.Value.Deleted)
            {
                best = (info, data, parsed.DeletedUtc);
            }
        }
        return best is { } b ? (b.InfoPath, b.DataPath) : null;
    }

    /// <summary>
    /// Reads a <c>$I</c> record. Version 1 (Vista to 8.1) holds a fixed
    /// 260-character path; version 2 (Windows 10 and later) a length-prefixed one.
    /// </summary>
    internal static (string OriginalPath, long Size, DateTime DeletedUtc)? ParseInfoFile(byte[] bytes)
    {
        if (bytes.Length < 24) return null;
        var version = BitConverter.ToInt64(bytes, 0);
        var size = BitConverter.ToInt64(bytes, 8);
        var fileTime = BitConverter.ToInt64(bytes, 16);
        DateTime deleted;
        try { deleted = DateTime.FromFileTimeUtc(fileTime); }
        catch (ArgumentOutOfRangeException) { return null; }

        string path;
        if (version == 2)
        {
            if (bytes.Length < 28) return null;
            var chars = BitConverter.ToInt32(bytes, 24);
            if (chars <= 0 || 28 + (long)chars * 2 > bytes.Length) return null;
            path = Encoding.Unicode.GetString(bytes, 28, chars * 2);
        }
        else if (version == 1)
        {
            if (bytes.Length < 24 + 520) return null;
            path = Encoding.Unicode.GetString(bytes, 24, 520);
        }
        else return null;

        var nul = path.IndexOf('\0');
        if (nul >= 0) path = path[..nul];
        if (path.Length == 0 || !Path.IsPathFullyQualified(path)) return null;
        return (path, size, deleted);
    }

    private static string? FirstReparsePointOnPath(string folder)
    {
        var current = new DirectoryInfo(folder);
        while (current is not null)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return current.FullName;
            current = current.Parent;
        }
        return null;
    }
}

public enum RecycleRestoreOutcome
{
    Restored,
    /// <summary>Still in the Recycle Bin, but it couldn't be put back.</summary>
    Refused,
    NotFound,
}
