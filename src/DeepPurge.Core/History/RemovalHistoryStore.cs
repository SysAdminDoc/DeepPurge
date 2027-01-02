using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.History;

/// <summary>What the Programs view should say about one installed program.</summary>
public sealed record ProgramChangeNote(InstalledProgram Program, string Note, bool CameBack);

public sealed class ReconcileResult
{
    public static ReconcileResult Empty { get; } = new();
    public List<ProgramChangeNote> Notes { get; } = new();
    /// <summary>Programs in the earlier snapshot that are gone now.</summary>
    public List<ProgramIdentity> RemovedSinceSnapshot { get; } = new();
    /// <summary>When the snapshot the Changed filter compares against was taken; null before there are two.</summary>
    public DateTime? ComparedWithUtc { get; set; }
}

public enum LockedLeftoverOutcome { Deleted, AlreadyGone, Replaced, Failed }

public sealed record LockedLeftoverResult(string Path, LockedLeftoverOutcome Outcome, string Reason);

public sealed record FinishRemovalResult(RemovalRecord Record, IReadOnlyList<LockedLeftoverResult> LockedFiles);

/// <summary>
/// The removal history kept in ProgramData\DeepPurge\RemovalHistory:
/// <c>removed-programs.json</c> (what DeepPurge removed, and the cleanup a
/// restart still owes) and <c>inventory.json</c> (the two snapshots the
/// Changed filter compares). Only an elevated DeepPurge writes it; every
/// read-modify-write holds the folder's lock file so two copies of
/// DeepPurge can't lose each other's update. A file that can't be read is
/// moved aside before anything new is written.
/// </summary>
public sealed class RemovalHistoryStore
{
    internal const int CurrentSchemaVersion = 1;
    internal const int MaxRecords = 500;
    internal const int MaxLockedFilesPerRecord = 200;
    internal static readonly TimeSpan PendingLifetime = TimeSpan.FromDays(30);
    internal static readonly TimeSpan CameBackNoteLifetime = TimeSpan.FromDays(14);

    private readonly ProtectedJsonFile<RemovalHistoryDocument> _removals;
    private readonly ProtectedJsonFile<InventoryDocument> _inventory;
    private readonly string _root;
    private readonly bool _requireTrustedAcl;

    public static RemovalHistoryStore Default { get; } = new(DataPaths.RemovalHistory, requireTrustedAcl: true);

    internal RemovalHistoryStore(string root, bool requireTrustedAcl)
    {
        _root = Path.GetFullPath(root);
        _requireTrustedAcl = requireTrustedAcl;
        _removals = new ProtectedJsonFile<RemovalHistoryDocument>(_root, "removed-programs.json", requireTrustedAcl);
        _inventory = new ProtectedJsonFile<InventoryDocument>(_root, "inventory.json", requireTrustedAcl, maximumBytes: 4 * 1024 * 1024);
    }

    private bool CanWrite => !_requireTrustedAcl || UserIdentity.IsProcessElevated;

    /// <summary>
    /// Records a finished uninstall. A 3010 or 1641 result also records the
    /// cleanup the restart owes. Returns false when nothing could be saved.
    /// </summary>
    public bool RecordRemoval(InstalledProgram program, int exitCode, ScanMode mode, DateTime nowUtc, BootStamp boot)
    {
        var identity = ProgramIdentity.From(program, forRemoval: true);
        return Update(_removals, NewRemovals, doc =>
        {
            doc.Records.RemoveAll(r => r.PendingCleanup is null && ProgramMatcher.Matches(r.Program, identity));
            doc.Records.Add(new RemovalRecord
            {
                Program = identity,
                RemovedUtc = nowUtc,
                ExitCode = exitCode,
                PendingCleanup = exitCode is 3010 or 1641
                    ? new PendingCleanup { RecordedBoot = boot, ScanMode = mode }
                    : null,
            });
            Trim(doc, nowUtc);
            return true;
        });
    }

    /// <summary>
    /// Adds leftovers whose delete failed to the restart cleanup of the
    /// program's newest pending record: each file by identity, and the files
    /// inside a failed folder. Nothing is added when no restart is pending.
    /// </summary>
    public int AddLockedLeftovers(InstalledProgram program, IEnumerable<(string Path, bool IsDirectory)> failed)
    {
        var identity = ProgramIdentity.From(program);
        var files = new List<LockedLeftover>();
        foreach (var (path, isDirectory) in failed)
        {
            foreach (var file in isDirectory ? FilesUnder(path) : new[] { path })
            {
                if (files.Count >= MaxLockedFilesPerRecord) break;
                if (HandleBoundFileOperations.TryReadFileFacts(file, out var id, out var size, out var lastWrite))
                    files.Add(new LockedLeftover
                    {
                        Path = file,
                        VolumeSerialNumber = id.VolumeSerialNumber,
                        FileIndex = id.FileIndex,
                        SizeBytes = size,
                        LastWriteUtcTicks = lastWrite,
                    });
            }
        }
        if (files.Count == 0) return 0;

        var added = 0;
        Update(_removals, NewRemovals, doc =>
        {
            var record = doc.Records
                .Where(r => r.PendingCleanup is not null && ProgramMatcher.Matches(r.Program, identity))
                .OrderByDescending(r => r.RemovedUtc)
                .FirstOrDefault();
            if (record is null) return false;
            var known = record.PendingCleanup!.LockedFiles.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                if (record.PendingCleanup.LockedFiles.Count >= MaxLockedFilesPerRecord) break;
                if (!known.Add(file.Path)) continue;
                record.PendingCleanup.LockedFiles.Add(file);
                added++;
            }
            return added > 0;
        });
        return added;
    }

    /// <summary>Removals whose uninstaller asked for a restart that has happened since.</summary>
    public IReadOnlyList<RemovalRecord> ReadyToFinish(BootStamp current, DateTime nowUtc)
    {
        var doc = Read(_removals);
        if (doc is null) return Array.Empty<RemovalRecord>();
        return doc.Records
            .Where(r => r.PendingCleanup is { } pending &&
                        nowUtc - r.RemovedUtc <= PendingLifetime &&
                        BootIdentity.RestartedSince(pending.RecordedBoot, r.RemovedUtc, current))
            .OrderBy(r => r.RemovedUtc)
            .ToList();
    }

    /// <summary>
    /// Deletes the record's locked leftovers that are still the same files,
    /// leaves replaced ones alone, and clears the pending cleanup.
    /// </summary>
    public FinishRemovalResult? FinishPending(string recordId)
        => FinishPending(recordId, f => HandleBoundFileOperations.DeleteFileIfIdentityMatches(
            f.Path,
            new FileObjectIdentity(f.VolumeSerialNumber, f.FileIndex),
            f.SizeBytes,
            f.LastWriteUtcTicks,
            "uninstall-leftover-after-restart",
            out var reason) switch
        {
            IdentityDeleteOutcome.Deleted => (LockedLeftoverOutcome.Deleted, ""),
            IdentityDeleteOutcome.Missing => (LockedLeftoverOutcome.AlreadyGone, ""),
            IdentityDeleteOutcome.Replaced => (LockedLeftoverOutcome.Replaced, reason),
            _ => (LockedLeftoverOutcome.Failed, reason),
        });

    internal FinishRemovalResult? FinishPending(string recordId, Func<LockedLeftover, (LockedLeftoverOutcome, string)> delete)
    {
        FinishRemovalResult? result = null;
        Update(_removals, NewRemovals, doc =>
        {
            var record = doc.Records.FirstOrDefault(r => r.Id == recordId && r.PendingCleanup is not null);
            if (record is null) return false;
            var outcomes = record.PendingCleanup!.LockedFiles
                .Select(f =>
                {
                    var (outcome, reason) = delete(f);
                    return new LockedLeftoverResult(f.Path, outcome, reason);
                })
                .ToList();
            record.PendingCleanup = null;
            result = new FinishRemovalResult(record, outcomes);
            return true;
        });
        return result;
    }

    /// <summary>Drops a pending cleanup without touching any file.</summary>
    public bool Dismiss(string recordId)
        => Update(_removals, NewRemovals, doc =>
        {
            var record = doc.Records.FirstOrDefault(r => r.Id == recordId && r.PendingCleanup is not null);
            if (record is null) return false;
            record.PendingCleanup = null;
            return true;
        });

    /// <summary>
    /// Compares a full inventory with the history: confirms removals that
    /// are gone, notes removed programs that came back, and rotates the
    /// inventory snapshots when something changed. An incomplete inventory
    /// confirms nothing and saves nothing, so it can't invent removals.
    /// </summary>
    public ReconcileResult Reconcile(IReadOnlyList<InstalledProgram> inventory, bool inventoryComplete, DateTime nowUtc)
    {
        if (!CanWrite) return ReconcileResult.Empty;
        var result = new ReconcileResult();
        var current = inventory.Select(p => (Program: p, Identity: ProgramIdentity.From(p))).ToList();
        var noted = new HashSet<InstalledProgram>(ReferenceEqualityComparer.Instance);

        Update(_removals, NewRemovals, doc =>
        {
            var changed = false;
            foreach (var record in doc.Records)
            {
                var match = current.FirstOrDefault(c => ProgramMatcher.Matches(record.Program, c.Identity)).Program;
                if (record.ConfirmedAbsentUtc is null)
                {
                    if (match is null && inventoryComplete)
                    {
                        record.ConfirmedAbsentUtc = nowUtc;
                        changed = true;
                    }
                    continue;
                }
                if (match is null)
                {
                    if (record.ReturnedUtc is not null && inventoryComplete)
                    {
                        record.ReturnedUtc = null;
                        changed = true;
                    }
                    continue;
                }
                if (record.ReturnedUtc is null)
                {
                    record.ReturnedUtc = nowUtc;
                    changed = true;
                }
                if (nowUtc - record.ReturnedUtc <= CameBackNoteLifetime && noted.Add(match))
                    result.Notes.Add(new ProgramChangeNote(
                        match,
                        $"Came back after removal on {record.RemovedUtc.ToLocalTime():d}",
                        CameBack: true));
            }
            return changed;
        });

        if (!inventoryComplete) return result;

        var snapshot = new InventorySnapshot
        {
            CapturedUtc = nowUtc,
            Programs = current.Select(c => c.Identity).ToList(),
        };
        InventorySnapshot? baseline = null;
        Update(_inventory, () => new InventoryDocument(), doc =>
        {
            if (doc.Latest is null)
            {
                doc.Latest = snapshot;
                return true;
            }
            // Half the inventory vanishing at once is a failed read, not a change.
            if (snapshot.Programs.Count < doc.Latest.Programs.Count / 2)
                return false;
            var rotate = !InventoryDiff.Compare(doc.Latest.Programs, snapshot.Programs).IsEmpty;
            if (rotate)
            {
                doc.Baseline = doc.Latest;
                doc.Latest = snapshot;
            }
            baseline = doc.Baseline;
            return rotate;
        });

        if (baseline is null) return result;
        result.ComparedWithUtc = baseline.CapturedUtc;
        var diff = InventoryDiff.Compare(baseline.Programs, snapshot.Programs);
        var since = baseline.CapturedUtc.ToLocalTime().ToString("d");
        foreach (var (program, identity) in current)
        {
            if (noted.Contains(program)) continue;
            if (diff.Added.Contains(identity))
                result.Notes.Add(new ProgramChangeNote(program, $"New since {since}", CameBack: false));
            else if (diff.Updated.FirstOrDefault(u => ReferenceEquals(u.After, identity)) is { } update)
                result.Notes.Add(new ProgramChangeNote(
                    program,
                    update.Before.DisplayVersion.Length > 0
                        ? $"Updated from {update.Before.DisplayVersion}"
                        : $"Changed since {since}",
                    CameBack: false));
        }
        result.RemovedSinceSnapshot.AddRange(diff.Removed);
        return result;
    }

    private static RemovalHistoryDocument NewRemovals() => new();

    private static void Trim(RemovalHistoryDocument doc, DateTime nowUtc)
    {
        foreach (var stale in doc.Records.Where(r => r.PendingCleanup is not null && nowUtc - r.RemovedUtc > PendingLifetime))
            stale.PendingCleanup = null;
        var excess = doc.Records.Count - MaxRecords;
        if (excess <= 0) return;
        var oldest = doc.Records
            .Where(r => r.PendingCleanup is null)
            .OrderBy(r => r.RemovedUtc)
            .Take(excess)
            .ToHashSet();
        doc.Records.RemoveAll(oldest.Contains);
    }

    private static IEnumerable<string> FilesUnder(string folder)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };
        try { return Directory.EnumerateFiles(folder, "*", options).Take(MaxLockedFilesPerRecord).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private TDoc? Read<TDoc>(ProtectedJsonFile<TDoc> file) where TDoc : class
    {
        if (!CanWrite) return null;
        TDoc? value = null;
        WithLock(() =>
        {
            if (file.TryRead(out var doc) == StoreReadStatus.Ok && SchemaOf(doc!) <= CurrentSchemaVersion)
                value = doc;
        });
        return value;
    }

    /// <summary>
    /// Loads the document under the lock, lets <paramref name="mutate"/>
    /// change it, and writes it back when it says so. A newer schema is
    /// never overwritten; an unreadable file is moved aside first.
    /// </summary>
    private bool Update<TDoc>(ProtectedJsonFile<TDoc> file, Func<TDoc> empty, Func<TDoc, bool> mutate) where TDoc : class
    {
        if (!CanWrite)
        {
            Log.Info("Removal history needs an elevated DeepPurge; nothing was saved.");
            return false;
        }

        var saved = false;
        WithLock(() =>
        {
            var status = file.TryRead(out var doc);
            if (status == StoreReadStatus.Ok && SchemaOf(doc!) > CurrentSchemaVersion)
            {
                Log.Warn($"{file.FilePath} is from a newer DeepPurge; leaving it as it is.");
                return;
            }
            if (status == StoreReadStatus.Unreadable) file.SetAsideUnreadable();
            if (status != StoreReadStatus.Ok) doc = empty();
            if (!mutate(doc!)) return;
            file.Write(doc!);
            saved = true;
        });
        return saved;
    }

    private static int SchemaOf(object doc) => doc switch
    {
        RemovalHistoryDocument r => r.SchemaVersion,
        InventoryDocument i => i.SchemaVersion,
        _ => CurrentSchemaVersion,
    };

    private void WithLock(Action body)
    {
        try
        {
            _removals.EnsureRoot();
            using var handle = AcquireLock();
            if (handle is null)
            {
                Log.Warn("Removal history is busy in another DeepPurge window; skipped this update.");
                return;
            }
            body();
        }
        catch (Exception ex)
        {
            Log.Warn($"Removal history couldn't be updated: {ex.Message}");
        }
    }

    private FileStream? AcquireLock()
    {
        var lockPath = Path.Combine(_root, ".lock");
        for (var attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
        }
        return null;
    }
}
