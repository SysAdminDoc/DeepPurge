using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DeepPurge.Core.App;
using DeepPurge.Core.Execution;

namespace DeepPurge.Core.Safety;

public class BackupManager
{
    private static string BackupRoot => DataPaths.Backups;

    // Allow the subset of chars Windows registry keys actually permit in paths.
    // Anything else is rejected rather than sanitized — if we saw a weird key,
    // something upstream is wrong and we shouldn't be blindly issuing reg.exe.
    private static readonly Regex SafeRegistryPath =
        new(@"^(HKLM|HKCU|HKCR|HKU|HKEY_[A-Z_]+)(\\[^""<>|\r\n]*)?$", RegexOptions.Compiled);

    public BackupManager()
    {
        try { Directory.CreateDirectory(BackupRoot); } catch { /* fallbacks to "" on failure */ }
    }

    public string BackupDirectory => BackupRoot;

    public string BackupRegistryKey(string registryPath)
    {
        if (string.IsNullOrEmpty(registryPath)) return "";

        var fullRegPath = NormalizeRegistryPath(registryPath);
        if (!SafeRegistryPath.IsMatch(fullRegPath)) return "";

        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var safeName = SanitizeForFileName(registryPath);
        if (safeName.Length > 100) safeName = safeName[..100];
        var backupFile = Path.Combine(BackupRoot, $"reg_{timestamp}_{safeName}.reg");

        try
        {
            var result = ExternalProcessRunner.Run(new ExternalProcessCommand("reg.exe")
            {
                Arguments = new[] { "export", fullRegPath, backupFile, "/y" },
                Timeout = TimeSpan.FromSeconds(30),
                RedactedArgumentIndexes = new HashSet<int> { 0, 1, 2 },
                RedactAbsolutePaths = true,
            });
            if (!result.Success)
                Diagnostics.Log.Warn($"Registry backup command failed ({result.Status}): {result.RedactedCommandLine}");
            if (!ValidateBackupFile(backupFile))
            {
                Diagnostics.Log.Warn($"Registry backup failed validation: {backupFile}");
                return "";
            }
            return backupFile;
        }
        catch { return ""; }
    }

    public bool RestoreRegistryBackup(string backupFile)
    {
        if (string.IsNullOrEmpty(backupFile) || !File.Exists(backupFile)) return false;
        try
        {
            var result = ExternalProcessRunner.Run(new ExternalProcessCommand("reg.exe")
            {
                Arguments = new[] { "import", backupFile },
                Timeout = TimeSpan.FromSeconds(30),
                RedactedArgumentIndexes = new HashSet<int> { 1 },
                RedactAbsolutePaths = true,
            });
            return result.Success;
        }
        catch { return false; }
    }

    public List<string> GetBackupFiles()
    {
        try
        {
            return Directory.GetFiles(BackupRoot, "*.reg")
                .OrderByDescending(File.GetCreationTime)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    public void CleanOldBackups(int keepDays = 30)
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-keepDays);
            foreach (var file in Directory.GetFiles(BackupRoot, "*.reg"))
            {
                try
                {
                    if (File.GetCreationTime(file) < cutoff)
                        HandleBoundFileOperations.DeleteFileWithinScope(
                            file,
                            BackupRoot,
                            out _);
                }
                catch { /* best-effort */ }
            }
        }
        catch { /* best-effort */ }
    }

    internal static bool ValidateBackupFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var fi = new FileInfo(path);
            if (fi.Length == 0) return false;
            using var sr = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
            var firstLine = sr.ReadLine();
            return firstLine != null && firstLine.Contains("Windows Registry Editor", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string NormalizeRegistryPath(string path) => path
        .Replace("HKLM\\", "HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase)
        .Replace("HKCU\\", "HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase)
        .Replace("HKCR\\", "HKEY_CLASSES_ROOT\\", StringComparison.OrdinalIgnoreCase)
        .Replace("HKU\\",  "HKEY_USERS\\",        StringComparison.OrdinalIgnoreCase);

    private static string SanitizeForFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c =>
            invalid.Contains(c) || c is '\\' or '/' or ':' ? '_' : c).ToArray());
        return cleaned.Trim('_');
    }
}

public static class RestorePointManager
{
    [DllImport("srclient.dll", CharSet = CharSet.Unicode)]
    private static extern bool SRSetRestorePointW(
        ref RESTOREPOINTINFO pRestorePtSpec,
        out STATEMGRSTATUS pSMgrStatus);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RESTOREPOINTINFO
    {
        public int dwEventType;
        public int dwRestorePtType;
        public long llSequenceNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STATEMGRSTATUS
    {
        public int nStatus;
        public long llSequenceNumber;
    }

    private const int BEGIN_SYSTEM_CHANGE = 100;
    private const int END_SYSTEM_CHANGE = 101;
    // SRRestorePtAPI.h restore point types.
    internal const int APPLICATION_UNINSTALL = 1;
    internal const int MODIFY_SETTINGS = 12;
    private const int CANCELLED_OPERATION = 13;

    /// <summary>Restore points are checked against this window; Windows makes at most one per 24 hours by default.</summary>
    private static readonly TimeSpan ReuseWindow = TimeSpan.FromHours(24);

    private static readonly AsyncLocal<IRestorePointApi?> ApiOverride = new();
    private static IRestorePointApi Api => ApiOverride.Value ?? NativeRestorePointApi.Instance;

    internal static IDisposable UseApiForTests(IRestorePointApi api)
    {
        var previous = ApiOverride.Value;
        ApiOverride.Value = api;
        return new ApiScope(previous);
    }

    /// <summary>
    /// A complete restore point for a manual checkpoint: started and ended
    /// in one call.
    /// </summary>
    public static RestorePointResult CreateRestorePoint(string description)
        => Complete(Begin(description, MODIFY_SETTINGS), systemChanged: true);

    /// <summary>
    /// Starts the restore point that covers an uninstall. Call
    /// <see cref="Complete"/> once the uninstaller has run, or didn't.
    /// </summary>
    public static RestorePointResult BeginForUninstall(string description)
        => Begin(description, APPLICATION_UNINSTALL);

    internal static RestorePointResult Begin(string description, int restorePointType)
    {
        if (string.IsNullOrWhiteSpace(description)) description = "DeepPurge Checkpoint";
        if (description.Length > 255) description = description[..255];

        var api = Api;
        var before = SafeList(api);
        var started = DateTime.Now;

        bool began;
        long sequence;
        int status;
        try
        {
            began = api.Begin(description, restorePointType, out sequence, out status);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // srclient.dll is missing on some editions; Checkpoint-Computer
            // makes a complete point (no END needed) or reports the 24-hour skip.
            return CheckpointComputerFallback(api, description, before);
        }
        catch (Exception ex)
        {
            return RestorePointResult.None($"System Restore failed: {ex.Message}");
        }

        if (!began || status != 0)
            return RestorePointResult.None(status switch
            {
                1058 => "System Restore is turned off (the service is disabled).",
                0 => "System Restore refused to start a restore point.",
                _ => $"System Restore refused to start a restore point (error {status}).",
            });

        return Classify(before, SafeList(api), started) with { PendingSequence = sequence };
    }

    /// <summary>
    /// Ends the system change. When nothing changed (the uninstaller never
    /// ran), the point is cancelled so Windows drops it.
    /// </summary>
    public static RestorePointResult Complete(RestorePointResult point, bool systemChanged)
    {
        if (point.PendingSequence == 0) return point;
        try
        {
            Api.End(point.PendingSequence, cancel: !systemChanged);
        }
        catch (Exception ex)
        {
            Diagnostics.Log.Warn($"Restore point #{point.PendingSequence} wasn't closed: {ex.Message}");
            return point with { PendingSequence = 0 };
        }

        if (!systemChanged && point.Outcome == RestorePointOutcome.Created)
            return RestorePointResult.None("Nothing changed, so the restore point was cancelled.") with { WasCancelled = true };
        return point with { PendingSequence = 0 };
    }

    private static RestorePointResult Classify(
        IReadOnlyList<(long Sequence, DateTime Created)>? before,
        IReadOnlyList<(long Sequence, DateTime Created)>? after,
        DateTime started)
    {
        if (before is null || after is null)
            return RestorePointResult.None(
                "Windows accepted the request, but the restore point list couldn't be read to confirm a point exists.");

        var known = before.Select(p => p.Sequence).ToHashSet();
        var created = after.Where(p => !known.Contains(p.Sequence)).OrderByDescending(p => p.Sequence).FirstOrDefault();
        if (created.Sequence != 0)
            return new RestorePointResult(RestorePointOutcome.Created, created.Sequence, created.Created, "");

        var recent = before
            .Where(p => started - p.Created < ReuseWindow)
            .OrderByDescending(p => p.Created)
            .FirstOrDefault();
        if (recent.Sequence != 0)
            return new RestorePointResult(RestorePointOutcome.ReusedRecent, recent.Sequence, recent.Created, "");

        return RestorePointResult.None(
            "Windows reported success, but no restore point appeared. System Protection may be off for the system drive.");
    }

    private static RestorePointResult CheckpointComputerFallback(
        IRestorePointApi api,
        string description,
        IReadOnlyList<(long Sequence, DateTime Created)>? before)
    {
        var started = DateTime.Now;
        try
        {
            var escaped = description.Replace("'", "''");
            var script = $"Checkpoint-Computer -Description '{escaped}' -RestorePointType 'APPLICATION_UNINSTALL'";
            var result = ExternalProcessRunner.Run(new ExternalProcessCommand("powershell.exe")
            {
                Arguments = new[] { "-NoProfile", "-Command", script },
                Timeout = TimeSpan.FromSeconds(120),
            });
            if (!result.Success)
                return RestorePointResult.None($"Checkpoint-Computer failed: {result.Status}");
        }
        catch (Exception ex)
        {
            return RestorePointResult.None($"Checkpoint-Computer failed: {ex.Message}");
        }
        return Classify(before, SafeList(api), started);
    }

    /// <summary>The restore point list, or null when it couldn't be read.</summary>
    private static IReadOnlyList<(long Sequence, DateTime Created)>? SafeList(IRestorePointApi api)
    {
        try { return api.List(); }
        catch (Exception ex)
        {
            Diagnostics.Log.Warn($"Restore point list failed: {ex.Message}");
            return null;
        }
    }

    private sealed class ApiScope(IRestorePointApi? previous) : IDisposable
    {
        public void Dispose() => ApiOverride.Value = previous;
    }

    private sealed class NativeRestorePointApi : IRestorePointApi
    {
        public static readonly NativeRestorePointApi Instance = new();

        public bool Begin(string description, int restorePointType, out long sequence, out int status)
        {
            var info = new RESTOREPOINTINFO
            {
                dwEventType = BEGIN_SYSTEM_CHANGE,
                dwRestorePtType = restorePointType,
                llSequenceNumber = 0,
                szDescription = description,
            };
            var ok = SRSetRestorePointW(ref info, out var state);
            sequence = state.llSequenceNumber;
            status = state.nStatus;
            return ok;
        }

        public void End(long sequence, bool cancel)
        {
            var info = new RESTOREPOINTINFO
            {
                dwEventType = END_SYSTEM_CHANGE,
                dwRestorePtType = cancel ? CANCELLED_OPERATION : 0,
                llSequenceNumber = sequence,
                szDescription = "",
            };
            if (!SRSetRestorePointW(ref info, out var state) || state.nStatus != 0)
                throw new InvalidOperationException($"SRSetRestorePointW END returned error {state.nStatus}.");
        }

        public IReadOnlyList<(long Sequence, DateTime Created)> List()
            => SystemRestoreManager.QueryRestorePoints()
                .Select(p => ((long)p.SequenceNumber, p.CreationTime))
                .ToList();
    }
}

internal interface IRestorePointApi
{
    bool Begin(string description, int restorePointType, out long sequence, out int status);
    void End(long sequence, bool cancel);
    IReadOnlyList<(long Sequence, DateTime Created)> List();
}

public enum RestorePointOutcome
{
    Created,
    ReusedRecent,
    None,
}

/// <summary>Which restore point covers a change, or why none does.</summary>
public sealed record RestorePointResult(
    RestorePointOutcome Outcome,
    long SequenceNumber,
    DateTime? CreatedAt,
    string Reason)
{
    /// <summary>The BEGIN_SYSTEM_CHANGE sequence still waiting for its END call; 0 when none.</summary>
    internal long PendingSequence { get; init; }

    /// <summary>True when the point was dropped because nothing changed, so a batch can try again on the next program.</summary>
    public bool WasCancelled { get; init; }

    public bool Covered => Outcome != RestorePointOutcome.None;

    public string Summary => Outcome switch
    {
        RestorePointOutcome.Created =>
            $"Restore point #{SequenceNumber} created {CreatedAt:yyyy-MM-dd HH:mm}.",
        RestorePointOutcome.ReusedRecent =>
            $"Windows makes one restore point a day, so restore point #{SequenceNumber} from {CreatedAt:yyyy-MM-dd HH:mm} covers this.",
        _ => $"No restore point covers this: {Reason}",
    };

    internal static RestorePointResult None(string reason)
        => new(RestorePointOutcome.None, 0, null, reason);
}
