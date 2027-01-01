using System.Text.Json;
using System.Text.Json.Serialization;
using DeepPurge.Core.App;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Diagnostics;

public record DeletionEntry(
    string Path,
    string Type,
    long SizeBytes,
    DateTime TimestampUtc,
    string Operation,
    int SchemaVersion = 1,
    string? OperationId = null,
    string Outcome = "Succeeded",
    string? BackupPath = null,
    string? BackupSha256 = null,
    string? RegistryHive = null,
    string? RegistrySubKey = null,
    string? RegistryValueName = null,
    string? RegistryView = null,
    string? ObjectIdentity = null,
    string? BackupOwnerSid = null,
    string? BackupDaclSddl = null,
    bool BackupAclTrusted = false,
    bool Recoverable = false)
{
    /// <summary>Display-only note on how this record can be restored; never written to the manifest.</summary>
    [JsonIgnore]
    public string? RestoreState { get; init; }
}

public record ManifestSummary(
    string FilePath,
    DateTime Date,
    int EntryCount,
    long TotalBytes);

public record RestoreResult(
    int RegistryRestored,
    int FilesRecoverable,
    int Unrecoverable,
    List<string> Details,
    int FilesRestored = 0);

public static class DeletionManifest
{
    private static readonly object _lock = new();
    private static readonly AsyncLocal<string?> ManifestPathOverride = new();

    public static string CurrentManifestPath =>
        ManifestPathOverride.Value ??
        DataPaths.InDataFolder(DataPaths.Logs, $"deletions-{DateTime.UtcNow:yyyy-MM-dd}.jsonl");

    internal static IDisposable UseManifestPathForTests(string path)
    {
        var previous = ManifestPathOverride.Value;
        ManifestPathOverride.Value = System.IO.Path.GetFullPath(path);
        return new ManifestPathScope(previous);
    }

    public static bool Record(
        string path,
        string type,
        long sizeBytes,
        string operation,
        string outcome = "Succeeded",
        bool recoverable = false)
    {
        var entry = new DeletionEntry(
            path,
            type,
            sizeBytes,
            DateTime.UtcNow,
            operation,
            Outcome: outcome,
            Recoverable: recoverable);
        return TryAppend(entry);
    }

    /// <summary>A file moved into one of DeepPurge's backup folders rather than deleted.</summary>
    internal static bool RecordMovedToBackup(string path, long sizeBytes, string operation, string backupPath)
        => TryAppend(new DeletionEntry(
            path,
            "file",
            sizeBytes,
            DateTime.UtcNow,
            operation,
            SchemaVersion: 2,
            Outcome: FileSystem.InstallerPackageCleaner.MovedOutcome,
            BackupPath: backupPath,
            Recoverable: true));

    public static void RecordFile(string path, string operation)
    {
        long size = 0;
        try { if (File.Exists(path)) size = new FileInfo(path).Length; }
        catch (Exception ex) { Log.Warn($"Failed to get file size for manifest: {ex.Message}"); }
        Record(path, "file", size, operation);
    }

    public static void RecordDirectory(string path, string operation)
    {
        Record(path, "directory", 0, operation);
    }

    public static void RecordRegistry(string path, string operation)
    {
        Record(path, "registry", 0, operation);
    }

    internal static bool RecordRegistryTransaction(
        string path,
        string operation,
        RegistryBackupArtifact artifact,
        string outcome)
    {
        var entry = new DeletionEntry(
            path,
            "registry",
            0,
            DateTime.UtcNow,
            operation,
            SchemaVersion: 2,
            OperationId: artifact.OperationId,
            Outcome: outcome,
            BackupPath: artifact.BackupPath,
            BackupSha256: artifact.BackupSha256,
            RegistryHive: artifact.Hive,
            RegistrySubKey: artifact.SubKey,
            RegistryValueName: artifact.ValueName,
            RegistryView: artifact.RegistryView,
            ObjectIdentity: artifact.ObjectIdentity,
            BackupOwnerSid: artifact.BackupOwnerSid,
            BackupDaclSddl: artifact.BackupDaclSddl,
            BackupAclTrusted: artifact.BackupAclTrusted,
            Recoverable: true);
        return TryAppend(entry);
    }

    public static List<ManifestSummary> ListManifests()
    {
        var results = new List<ManifestSummary>();
        try
        {
            var dir = DataPaths.Logs;
            if (!Directory.Exists(dir)) return results;
            foreach (var file in Directory.GetFiles(dir, "deletions-*.jsonl").OrderByDescending(f => f))
            {
                var entries = LoadEntriesFromFile(file);
                if (entries.Count == 0) continue;
                var name = System.IO.Path.GetFileNameWithoutExtension(file);
                var dateStr = name.Replace("deletions-", "");
                if (!DateTime.TryParse(dateStr, out var date)) continue;
                results.Add(new ManifestSummary(file, date, entries.Count, entries.Sum(e => e.SizeBytes)));
            }
        }
        catch (Exception ex) { Log.Warn($"Failed to list manifests: {ex.Message}"); }
        return results;
    }

    public static List<DeletionEntry> LoadManifest(DateTime date)
    {
        var path = ManifestPathOverride.Value ??
            System.IO.Path.Combine(DataPaths.Logs, $"deletions-{date:yyyy-MM-dd}.jsonl");
        return File.Exists(path) ? LoadEntriesFromFile(path) : new();
    }

    public static RestoreResult RestoreFromManifest(DateTime date, bool dryRun = false)
    {
        var entries = LoadManifest(date);
        int regRestored = 0, recoverable = 0, unrecoverable = 0, filesRestored = 0;
        var details = new List<string>();

        foreach (var entry in entries)
        {
            if (entry.Outcome.Equals("Snapshot", StringComparison.OrdinalIgnoreCase))
            {
                // A copy taken before an uninstaller ran. Putting it back would
                // list a program that's gone, so it's reported, not restored.
                details.Add($"Saved before the uninstaller ran (kept, not restored): {entry.Path}");
                continue;
            }

            if (entry.Type == "restore-point")
            {
                // Not a deletion: which System Restore point covered an uninstall.
                details.Add($"{entry.Operation}: {entry.Outcome}");
                continue;
            }

            if (IsUncertainRegistryRecord(entry))
            {
                // The delete may have changed nothing, part of the key, or all
                // of it. Importing it with everything else could overwrite
                // later changes, so it only restores on its own.
                details.Add($"Not confirmed, so not part of this restore (restore operation {entry.OperationId} on its own): {entry.Path}");
                continue;
            }

            if (!IsConfirmedEntry(entry))
            {
                details.Add($"Skipped non-confirmed deletion record: {entry.Path}");
                continue;
            }

            if (IsRegistryEntry(entry))
            {
                var store = RegistryBackupStore.Production;
                if (store.TryValidateForRestore(entry, out var backupFile, out var validationReason))
                {
                    if (!dryRun)
                    {
                        if (ImportRegistryBackup(backupFile, details)) regRestored++;
                    }
                    else
                    {
                        regRestored++;
                        details.Add($"[dry-run] Would restore registry from {backupFile}");
                    }
                }
                else
                {
                    unrecoverable++;
                    details.Add($"Registry restore blocked for {entry.Path}: {validationReason}");
                }
            }
            else if (entry.Outcome.Equals(FileSystem.InstallerPackageCleaner.MovedOutcome, StringComparison.OrdinalIgnoreCase))
            {
                if (FileSystem.InstallerPackageCleaner.TryRestore(FileSystem.InstallerCacheHost.Windows, entry, dryRun, out var detail))
                {
                    if (dryRun) recoverable++;
                    else filesRestored++;
                }
                else if (!File.Exists(entry.Path))
                {
                    unrecoverable++;
                }
                details.Add(detail);
            }
            else if (!entry.Recoverable ||
                     entry.Operation.Contains("secure", StringComparison.OrdinalIgnoreCase) ||
                     entry.Outcome.Equals("SecurelyDeleted", StringComparison.OrdinalIgnoreCase) ||
                     entry.Operation.Contains("wipe", StringComparison.OrdinalIgnoreCase))
            {
                unrecoverable++;
                details.Add($"Permanently deleted (unrecoverable): {entry.Path}");
            }
            else
            {
                if (File.Exists(entry.Path) || Directory.Exists(entry.Path))
                {
                    details.Add($"Already exists (skipped): {entry.Path}");
                }
                else if (dryRun)
                {
                    if (RecycleBinRestorer.IsInRecycleBin(entry.Path, entry.TimestampUtc))
                    {
                        recoverable++;
                        details.Add($"[dry-run] Would restore from the Recycle Bin: {entry.Path}");
                    }
                    else
                    {
                        unrecoverable++;
                        details.Add($"Not in the Recycle Bin anymore: {entry.Path}");
                    }
                }
                else
                {
                    switch (RecycleBinRestorer.TryRestore(entry.Path, entry.TimestampUtc, out var reason))
                    {
                        case RecycleRestoreOutcome.Restored:
                            filesRestored++;
                            details.Add($"Restored from the Recycle Bin: {entry.Path}");
                            break;
                        case RecycleRestoreOutcome.Refused:
                            recoverable++;
                            details.Add($"Still in the Recycle Bin, not restored ({reason}): {entry.Path}");
                            break;
                        default:
                            unrecoverable++;
                            details.Add($"Not in the Recycle Bin anymore: {entry.Path}");
                            break;
                    }
                }
            }
        }

        return new RestoreResult(regRestored, recoverable, unrecoverable, details, filesRestored);
    }

    /// <summary>
    /// A registry delete that wrote its backup and then failed or stopped
    /// partway ("Prepared" or "Failed"). It may have changed nothing or only
    /// part of the key, so it never joins a date-wide restore.
    /// </summary>
    public static bool IsUncertainRegistryRecord(DeletionEntry entry)
        => IsRegistryEntry(entry) &&
           !string.IsNullOrWhiteSpace(entry.OperationId) &&
           (entry.Outcome.Equals("Prepared", StringComparison.OrdinalIgnoreCase) ||
            entry.Outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase));

    /// <summary>"not applied" when the live key still matches its backup, otherwise "may be partly applied".</summary>
    public static string DescribeUncertain(DeletionEntry entry)
        => Registry.RegistryLiveState.Read(entry) == Registry.RegistryLiveStateKind.Unchanged
            ? "not applied"
            : "may be partly applied";

    /// <summary>
    /// Restores one unconfirmed registry record the user picked. The live key
    /// and the backup are both checked again right before the import.
    /// </summary>
    public static RestoreResult RestoreOperation(DateTime date, string operationId, bool dryRun = false)
        => RestoreOperation(date, operationId, dryRun, RegistryBackupStore.Production);

    internal static RestoreResult RestoreOperation(
        DateTime date,
        string operationId,
        bool dryRun,
        RegistryBackupStore store)
    {
        var details = new List<string>();
        var entry = LoadManifest(date).FirstOrDefault(e =>
            string.Equals(e.OperationId, operationId, StringComparison.OrdinalIgnoreCase));
        if (entry == null || !IsUncertainRegistryRecord(entry))
        {
            details.Add($"No unconfirmed registry record {operationId} on {date:yyyy-MM-dd}. Confirmed records restore with the whole date.");
            return new RestoreResult(0, 0, 1, details);
        }

        if (Registry.RegistryLiveState.Read(entry) == Registry.RegistryLiveStateKind.Unchanged)
        {
            details.Add($"Not applied: {entry.Path} is exactly as it was backed up, so there's nothing to restore.");
            return new RestoreResult(0, 0, 0, details);
        }

        if (!store.TryValidateForRestore(entry, out var backupFile, out var reason))
        {
            details.Add($"Registry restore blocked for {entry.Path}: {reason}");
            return new RestoreResult(0, 0, 1, details);
        }

        if (dryRun)
        {
            details.Add($"[dry-run] Would restore {entry.Path} from its backup (may be partly applied)");
            return new RestoreResult(1, 0, 0, details);
        }

        if (!ImportRegistryBackup(backupFile, details))
            return new RestoreResult(0, 0, 1, details);
        details.Add($"Restored {entry.Path} from its backup (it may have been partly applied)");
        return new RestoreResult(1, 0, 0, details);
    }

    private static bool IsRegistryEntry(DeletionEntry entry)
        => entry.Type == "registry" ||
           entry.Path.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) ||
           entry.Path.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase) ||
           entry.Path.StartsWith("HKCR", StringComparison.OrdinalIgnoreCase);

    private static bool ImportRegistryBackup(string backupFile, List<string> details)
    {
        try
        {
            var registryTool = Path.Combine(Environment.SystemDirectory, "reg.exe");
            var process = ExternalProcessRunner.Run(new ExternalProcessCommand(registryTool)
            {
                Arguments = new[] { "import", backupFile },
                Timeout = TimeSpan.FromSeconds(15),
                RedactedArgumentIndexes = new HashSet<int> { 1 },
                RedactAbsolutePaths = true,
            });
            if (process.Success) return true;
            details.Add($"reg import failed for backup: {process.Status}");
        }
        catch (Exception ex) { details.Add($"reg import failed: {ex.Message}"); }
        return false;
    }

    private static bool IsConfirmedEntry(DeletionEntry entry)
        => entry.Outcome.Equals("Succeeded", StringComparison.OrdinalIgnoreCase) ||
           entry.Outcome.Equals("Recycled", StringComparison.OrdinalIgnoreCase) ||
           entry.Outcome.Equals("PermanentlyDeleted", StringComparison.OrdinalIgnoreCase) ||
           entry.Outcome.Equals("SecurelyDeleted", StringComparison.OrdinalIgnoreCase) ||
           entry.Outcome.Equals(FileSystem.InstallerPackageCleaner.MovedOutcome, StringComparison.OrdinalIgnoreCase);

    private static List<DeletionEntry> LoadEntriesFromFile(string filePath)
    {
        var entries = new List<DeletionEntry>();
        var operationIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var lines = reader.ReadToEnd().Split(
                new[] { "\r\n", "\n" },
                StringSplitOptions.None);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var e = JsonSerializer.Deserialize<DeletionEntry>(line);
                    if (e == null) continue;
                    if (!string.IsNullOrWhiteSpace(e.OperationId) &&
                        operationIndexes.TryGetValue(e.OperationId, out var existingIndex))
                    {
                        entries[existingIndex] = e;
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(e.OperationId))
                            operationIndexes[e.OperationId] = entries.Count;
                        entries.Add(e);
                    }
                }
                catch (Exception ex) { Log.Warn($"Malformed manifest line in {filePath}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn($"Failed to load manifest {filePath}: {ex.Message}"); }
        return entries;
    }

    private static bool TryAppend(DeletionEntry entry)
    {
        try
        {
            var json = JsonSerializer.Serialize(entry);
            lock (_lock)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CurrentManifestPath)!);
                using var stream = new FileStream(
                    CurrentManifestPath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, System.Text.Encoding.UTF8);
                writer.WriteLine(json);
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Failed to write deletion manifest: {ex.Message}");
            return false;
        }
    }

    private sealed class ManifestPathScope(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            ManifestPathOverride.Value = previous;
            _disposed = true;
        }
    }
}
