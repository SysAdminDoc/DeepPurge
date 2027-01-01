using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;
using global::Microsoft.Win32;

namespace DeepPurge.Core.Registry;

public enum RegistryDeletionStatus
{
    Deleted,
    DryRun,
    SkippedMalformedPath,
    SkippedUnsafePath,
    SkippedMissing,
    SkippedSymlink,
    SkippedDrift,
    BackupFailed,
    ManifestFailed,
    Failed,
    /// <summary>Captured into the protected backup store; nothing was deleted.</summary>
    Snapshotted,
}

public readonly record struct RegistryPathParts(
    RegistryHive Hive,
    string HiveName,
    string SubKey)
{
    public string CanonicalPath => $"{HiveName}\\{SubKey}";
}

public readonly record struct RegistryDeletionResult(
    RegistryDeletionStatus Status,
    string Path,
    string? BackupPath = null,
    string? ErrorMessage = null,
    string? OperationId = null,
    string? BackupSha256 = null)
{
    public bool Deleted => Status == RegistryDeletionStatus.Deleted;
}

/// <summary>
/// Single choke point for destructive registry key/value cleanup. Paths are
/// resolved once through no-follow handles; backup, identity revalidation, and
/// mutation all operate on those handles.
/// </summary>
public static class RegistryDeletion
{
    /// <summary>
    /// Saves a key tree into the administrator-owned backup store without
    /// deleting anything, and records it in the deletion manifest. Used for
    /// an Uninstall key before its uninstaller runs, since the uninstaller
    /// usually removes the key before the leftover step sees it.
    /// </summary>
    public static RegistryDeletionResult SnapshotKeyTree(string registryPath, string operation)
        => SnapshotKeyTree(registryPath, operation, RegistryBackupStore.Production);

    internal static RegistryDeletionResult SnapshotKeyTree(
        string registryPath,
        string operation,
        RegistryBackupStore backupStore)
    {
        if (!TryParseKeyPath(registryPath, out var target))
            return Result(RegistryDeletionStatus.SkippedMalformedPath, registryPath);

        try
        {
            var openStatus = RegistryNative.TryOpenForKeyDeletion(target, out var chain);
            if (openStatus != RegistryOpenStatus.Opened)
                return Result(MapOpenStatus(openStatus), target.CanonicalPath);

            using (chain)
            {
                var snapshot = RegistryNative.CaptureTree(target, chain!.Target);
                var artifact = backupStore.Create(snapshot);
                if (artifact == null ||
                    backupStore.RequiresTrustedAcl && !artifact.BackupAclTrusted)
                    return Result(RegistryDeletionStatus.BackupFailed, target.CanonicalPath);

                if (!DeletionManifest.RecordRegistryTransaction(target.CanonicalPath, operation, artifact, "Snapshot"))
                    Log.Warn($"Saved {target.CanonicalPath}, but the deletion manifest didn't record it.");
                return Result(
                    RegistryDeletionStatus.Snapshotted,
                    target.CanonicalPath,
                    artifact.BackupPath,
                    operationId: artifact.OperationId,
                    backupSha256: artifact.BackupSha256);
            }
        }
        catch (Exception ex)
        {
            return Result(RegistryDeletionStatus.Failed, target.CanonicalPath, errorMessage: ex.Message);
        }
    }

    public static RegistryDeletionResult DeleteKeyTree(
        string registryPath,
        string operation,
        bool dryRun = false)
        => DeleteKeyTree(
            registryPath,
            operation,
            dryRun,
            RegistryBackupStore.Production);

    /// <param name="visibleClassesCopyOnly">
    /// For an HKCR path, delete only the copy the merged view shows (the
    /// user's, else the machine's) rather than every copy. Used when the
    /// decision came from reading that view, as the context-menu scan does,
    /// so a working machine-wide entry behind a broken per-user one stays.
    /// </param>
    internal static RegistryDeletionResult DeleteKeyTree(
        string registryPath,
        string operation,
        bool dryRun,
        RegistryBackupStore backupStore,
        bool visibleClassesCopyOnly = false)
    {
        if (!TryParseKeyPath(registryPath, out var target))
            return Result(RegistryDeletionStatus.SkippedMalformedPath, registryPath);

        if (!SafetyGuard.IsRegistryPathSafeToDelete(target.CanonicalPath) || IsUserHiveRoot(target))
            return Result(RegistryDeletionStatus.SkippedUnsafePath, target.CanonicalPath);

        if (target.Hive == RegistryHive.ClassesRoot)
            return DeleteClassesRootParts(target, valueName: null,
                part => part.Hive == RegistryHive.ClassesRoot
                    ? DeleteKeyTreeCore(part, operation, dryRun, backupStore)
                    : DeleteKeyTree(part.CanonicalPath, operation, dryRun, backupStore),
                visibleClassesCopyOnly);
        return DeleteKeyTreeCore(target, operation, dryRun, backupStore);
    }

    private static RegistryDeletionResult DeleteKeyTreeCore(
        RegistryPathParts target,
        string operation,
        bool dryRun,
        RegistryBackupStore backupStore)
    {
        RegistryBackupArtifact? artifact = null;
        var prepared = false;
        try
        {
            var openStatus = RegistryNative.TryOpenForKeyDeletion(target, out var chain);
            if (openStatus != RegistryOpenStatus.Opened)
                return Result(MapOpenStatus(openStatus), target.CanonicalPath);

            using (chain)
            {
                var before = RegistryNative.CaptureTree(target, chain!.Target);
                if (dryRun)
                    return Result(RegistryDeletionStatus.DryRun, target.CanonicalPath);

                artifact = backupStore.Create(before);
                if (artifact == null ||
                    backupStore.RequiresTrustedAcl && !artifact.BackupAclTrusted)
                    return Result(RegistryDeletionStatus.BackupFailed, target.CanonicalPath);

                var afterBackup = RegistryNative.CaptureTree(target, chain.Target);
                if (!before.ObjectIdentity.Equals(
                        afterBackup.ObjectIdentity,
                        StringComparison.Ordinal))
                {
                    backupStore.Discard(artifact);
                    return Result(
                        RegistryDeletionStatus.SkippedDrift,
                        target.CanonicalPath,
                        errorMessage: "The registry tree changed while its rollback artifact was created.");
                }

                prepared = DeletionManifest.RecordRegistryTransaction(
                    target.CanonicalPath,
                    operation,
                    artifact,
                    "Prepared");
                if (!prepared)
                {
                    backupStore.Discard(artifact);
                    return Result(
                        RegistryDeletionStatus.ManifestFailed,
                        target.CanonicalPath,
                        errorMessage: "The write-ahead deletion record could not be persisted.");
                }

                RegistryNative.DeleteTree(chain.Target);
            }

            DeletionManifest.RecordRegistryTransaction(
                target.CanonicalPath,
                operation,
                artifact,
                "Succeeded");
            return Result(
                RegistryDeletionStatus.Deleted,
                target.CanonicalPath,
                artifact.BackupPath,
                operationId: artifact.OperationId,
                backupSha256: artifact.BackupSha256);
        }
        catch (Exception ex)
        {
            if (artifact != null)
            {
                if (prepared)
                {
                    DeletionManifest.RecordRegistryTransaction(
                        target.CanonicalPath,
                        operation,
                        artifact,
                        "Failed");
                }
                else
                {
                    backupStore.Discard(artifact);
                }
            }

            Log.Warn($"Registry key delete failed '{target.CanonicalPath}': {ex.Message}");
            return Result(
                RegistryDeletionStatus.Failed,
                target.CanonicalPath,
                artifact?.BackupPath,
                ex.Message,
                artifact?.OperationId,
                artifact?.BackupSha256);
        }
    }

    public static RegistryDeletionResult DeleteValue(
        string registryValuePath,
        string operation,
        bool dryRun = false)
        => DeleteValue(
            registryValuePath,
            operation,
            dryRun,
            RegistryBackupStore.Production);

    internal static RegistryDeletionResult DeleteValue(
        string registryValuePath,
        string operation,
        bool dryRun,
        RegistryBackupStore backupStore)
    {
        if (!TryParseValuePath(registryValuePath, out var target, out var valueName))
            return Result(RegistryDeletionStatus.SkippedMalformedPath, registryValuePath);
        return DeleteValueCore(target, valueName, operation, dryRun, backupStore);
    }

    /// <summary>
    /// Deletes one value when its name may itself contain backslashes (a
    /// MuiCache row is named after a full path), so it can't be joined to
    /// the key path and split again.
    /// </summary>
    public static RegistryDeletionResult DeleteNamedValue(
        string registryKeyPath,
        string valueName,
        string operation,
        bool dryRun = false)
        => DeleteNamedValue(registryKeyPath, valueName, operation, dryRun, RegistryBackupStore.Production);

    internal static RegistryDeletionResult DeleteNamedValue(
        string registryKeyPath,
        string valueName,
        string operation,
        bool dryRun,
        RegistryBackupStore backupStore)
    {
        if (string.IsNullOrEmpty(valueName) || !TryParseKeyPath(registryKeyPath, out var target))
            return Result(RegistryDeletionStatus.SkippedMalformedPath, $"{registryKeyPath}\\{valueName}");
        return DeleteValueCore(target, valueName, operation, dryRun, backupStore);
    }

    private static RegistryDeletionResult DeleteValueCore(
        RegistryPathParts target,
        string valueName,
        string operation,
        bool dryRun,
        RegistryBackupStore backupStore)
    {
        var canonicalValuePath = $"{target.CanonicalPath}\\{valueName}";
        if (!SafetyGuard.IsRegistryPathSafeToDelete(canonicalValuePath))
            return Result(RegistryDeletionStatus.SkippedUnsafePath, canonicalValuePath);

        if (target.Hive == RegistryHive.ClassesRoot && UserContext.Current.Sid is { Length: > 0 })
            return DeleteClassesRootParts(target, valueName,
                part => DeleteValueCore(part, valueName, operation, dryRun, backupStore));

        RegistryBackupArtifact? artifact = null;
        var prepared = false;
        try
        {
            var openStatus = RegistryNative.TryOpenForValueDeletion(target, out var chain);
            if (openStatus != RegistryOpenStatus.Opened)
                return Result(MapOpenStatus(openStatus), canonicalValuePath);

            using (chain)
            {
                var before = RegistryNative.CaptureValue(target, valueName, chain!.Target);
                if (before == null)
                    return Result(RegistryDeletionStatus.SkippedMissing, canonicalValuePath);
                if (dryRun)
                    return Result(RegistryDeletionStatus.DryRun, canonicalValuePath);

                artifact = backupStore.Create(before);
                if (artifact == null ||
                    backupStore.RequiresTrustedAcl && !artifact.BackupAclTrusted)
                    return Result(RegistryDeletionStatus.BackupFailed, canonicalValuePath);

                var afterBackup = RegistryNative.CaptureValue(target, valueName, chain.Target);
                if (afterBackup == null ||
                    !before.ObjectIdentity.Equals(
                        afterBackup.ObjectIdentity,
                        StringComparison.Ordinal))
                {
                    backupStore.Discard(artifact);
                    return Result(
                        RegistryDeletionStatus.SkippedDrift,
                        canonicalValuePath,
                        errorMessage: "The registry value changed while its rollback artifact was created.");
                }

                prepared = DeletionManifest.RecordRegistryTransaction(
                    canonicalValuePath,
                    operation,
                    artifact,
                    "Prepared");
                if (!prepared)
                {
                    backupStore.Discard(artifact);
                    return Result(
                        RegistryDeletionStatus.ManifestFailed,
                        canonicalValuePath,
                        errorMessage: "The write-ahead deletion record could not be persisted.");
                }

                if (!RegistryNative.DeleteValue(chain.Target, valueName))
                    throw new InvalidOperationException(
                        "The registry value disappeared immediately before deletion.");
            }

            DeletionManifest.RecordRegistryTransaction(
                canonicalValuePath,
                operation,
                artifact,
                "Succeeded");
            return Result(
                RegistryDeletionStatus.Deleted,
                canonicalValuePath,
                artifact.BackupPath,
                operationId: artifact.OperationId,
                backupSha256: artifact.BackupSha256);
        }
        catch (Exception ex)
        {
            if (artifact != null)
            {
                if (prepared)
                {
                    DeletionManifest.RecordRegistryTransaction(
                        canonicalValuePath,
                        operation,
                        artifact,
                        "Failed");
                }
                else
                {
                    backupStore.Discard(artifact);
                }
            }

            Log.Warn($"Registry value delete failed '{canonicalValuePath}': {ex.Message}");
            return Result(
                RegistryDeletionStatus.Failed,
                canonicalValuePath,
                artifact?.BackupPath,
                ex.Message,
                artifact?.OperationId,
                artifact?.BackupSha256);
        }
    }

    public static bool TryParseKeyPath(string registryPath, out RegistryPathParts target)
    {
        target = default;
        if (string.IsNullOrWhiteSpace(registryPath)) return false;

        var trimmed = registryPath.Trim().TrimEnd('\\');
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Any(c => c is '"' or '<' or '>' or '|' or '\r' or '\n'))
            return false;

        var split = trimmed.IndexOf('\\');
        if (split <= 0 || split == trimmed.Length - 1) return false;

        var hiveToken = trimmed[..split];
        var subKey = trimmed[(split + 1)..];
        if (subKey.Length == 0 || subKey.Split('\\').Any(string.IsNullOrWhiteSpace))
            return false;

        if (!TryResolveHive(hiveToken, out var hive, out var hiveName))
            return false;

        // HKCU always means the person at the desktop, which is the hive the
        // scanners read. Under Administrator Protection the process's own
        // HKEY_CURRENT_USER is the elevated account's, so go through HKU.
        var user = UserContext.Current;
        if (hive == RegistryHive.CurrentUser && !string.IsNullOrEmpty(user.Sid) &&
            TrySplitClassesLink(subKey, out var classesRest))
        {
            hive = RegistryHive.Users;
            hiveName = "HKU";
            subKey = JoinClassesHive(user.Sid, classesRest);
        }
        else if (hive == RegistryHive.CurrentUser && !user.IsProcessUser && !string.IsNullOrEmpty(user.Sid))
        {
            hive = RegistryHive.Users;
            hiveName = "HKU";
            subKey = $@"{user.Sid}\{subKey}";
        }
        else if (hive == RegistryHive.Users)
        {
            var sidEnd = subKey.IndexOf('\\');
            if (sidEnd > 0 &&
                !subKey[..sidEnd].EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) &&
                TrySplitClassesLink(subKey[(sidEnd + 1)..], out var userClassesRest))
                subKey = JoinClassesHive(subKey[..sidEnd], userClassesRest);
        }

        target = new RegistryPathParts(hive, hiveName, subKey);
        return true;
    }

    /// <summary>
    /// <c>Software\Classes</c> in a user's hive is a registry link to that
    /// user's own classes hive, <c>HKU\&lt;SID&gt;_Classes</c>. The no-follow
    /// opener refuses links, so paths through it are rewritten to the real hive.
    /// </summary>
    private static bool TrySplitClassesLink(string subKey, out string rest)
    {
        const string link = @"Software\Classes";
        rest = string.Empty;
        if (subKey.Equals(link, StringComparison.OrdinalIgnoreCase)) return true;
        if (!subKey.StartsWith(link + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        rest = subKey[(link.Length + 1)..];
        return true;
    }

    private static string JoinClassesHive(string sid, string rest)
        => rest.Length == 0 ? $"{sid}_Classes" : $@"{sid}_Classes\{rest}";

    /// <summary>A whole user hive (<c>HKU\&lt;SID&gt;</c> or its classes hive) is never a cleanup target.</summary>
    private static bool IsUserHiveRoot(RegistryPathParts target)
        => target.Hive == RegistryHive.Users && target.SubKey.IndexOf('\\') < 0;

    /// <summary>
    /// HKCR is a merged view of the desktop user's classes and HKLM\Software\Classes.
    /// A backup taken through it says HKEY_CLASSES_ROOT, and reg import writes such
    /// keys to HKLM, so a per-user association would come back for every user.
    /// Each real copy is handled on its own, with a backup naming its own hive.
    /// </summary>
    internal static RegistryDeletionResult DeleteClassesRootParts(
        RegistryPathParts target,
        string? valueName,
        Func<RegistryPathParts, RegistryDeletionResult> deletePart,
        bool visibleCopyOnly = false)
    {
        var requested = valueName is null ? target.CanonicalPath : $"{target.CanonicalPath}\\{valueName}";
        var userSid = UserContext.Current.Sid;
        if (string.IsNullOrEmpty(userSid))
            return deletePart(target);

        var parts = new[]
        {
            new RegistryPathParts(RegistryHive.Users, "HKU", JoinClassesHive(userSid, target.SubKey)),
            new RegistryPathParts(RegistryHive.LocalMachine, "HKLM", $@"SOFTWARE\Classes\{target.SubKey}"),
        };
        if (visibleCopyOnly)
        {
            // The user's copy hides the machine's in the merged view, so the
            // first copy that exists is the one the caller looked at.
            foreach (var part in parts)
            {
                var attempt = deletePart(part);
                if (attempt.Status != RegistryDeletionStatus.SkippedMissing) return attempt;
            }
            return Result(RegistryDeletionStatus.SkippedMissing, requested);
        }

        var results = parts
            .Select(deletePart)
            .Where(r => r.Status != RegistryDeletionStatus.SkippedMissing)
            .ToList();

        if (results.Count == 0) return Result(RegistryDeletionStatus.SkippedMissing, requested);
        if (results.Count == 1) return results[0];

        var first = results[0];
        var problem = results.FindIndex(r => r.Status is not (RegistryDeletionStatus.Deleted or RegistryDeletionStatus.DryRun));
        if (problem < 0)
            return Result(first.Status, requested, first.BackupPath, operationId: first.OperationId, backupSha256: first.BackupSha256);

        var failed = results[problem];
        var done = string.Join(", ", results.Where(r => r.Deleted).Select(r => r.Path));
        var message = $"{failed.Path}: {failed.ErrorMessage ?? failed.Status.ToString()}" +
                      (done.Length > 0 ? $". Removed {done}, which can be restored from its backup." : ".");
        return Result(failed.Status, requested, failed.BackupPath, message, failed.OperationId, failed.BackupSha256);
    }

    public static bool TryParseValuePath(
        string registryValuePath,
        out RegistryPathParts keyTarget,
        out string valueName)
    {
        keyTarget = default;
        valueName = string.Empty;
        if (!TryParseKeyPath(registryValuePath, out var fullTarget)) return false;

        var lastSlash = fullTarget.SubKey.LastIndexOf('\\');
        if (lastSlash <= 0 || lastSlash == fullTarget.SubKey.Length - 1) return false;

        valueName = fullTarget.SubKey[(lastSlash + 1)..];
        if (string.IsNullOrWhiteSpace(valueName)) return false;

        keyTarget = new RegistryPathParts(
            fullTarget.Hive,
            fullTarget.HiveName,
            fullTarget.SubKey[..lastSlash]);
        return true;
    }

    private static RegistryDeletionStatus MapOpenStatus(RegistryOpenStatus status)
        => status switch
        {
            RegistryOpenStatus.Missing => RegistryDeletionStatus.SkippedMissing,
            RegistryOpenStatus.SymbolicLink => RegistryDeletionStatus.SkippedSymlink,
            _ => RegistryDeletionStatus.Failed,
        };

    private static bool TryResolveHive(string hiveToken, out RegistryHive hive, out string hiveName)
    {
        switch (hiveToken.ToUpperInvariant())
        {
            case "HKCU":
            case "HKEY_CURRENT_USER":
                hive = RegistryHive.CurrentUser;
                hiveName = "HKCU";
                return true;
            case "HKLM":
            case "HKEY_LOCAL_MACHINE":
                hive = RegistryHive.LocalMachine;
                hiveName = "HKLM";
                return true;
            case "HKCR":
            case "HKEY_CLASSES_ROOT":
                hive = RegistryHive.ClassesRoot;
                hiveName = "HKCR";
                return true;
            case "HKU":
            case "HKEY_USERS":
                hive = RegistryHive.Users;
                hiveName = "HKU";
                return true;
            default:
                hive = default;
                hiveName = string.Empty;
                return false;
        }
    }

    private static RegistryDeletionResult Result(
        RegistryDeletionStatus status,
        string path,
        string? backupPath = null,
        string? errorMessage = null,
        string? operationId = null,
        string? backupSha256 = null)
        => new(status, path, backupPath, errorMessage, operationId, backupSha256);
}
