using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Schedule;

namespace DeepPurge.Core.FileSystem;

/// <summary>
/// The cached packages one way of reading Windows Installer's registrations
/// found. <see cref="Problem"/> is set when the read stopped partway, so an
/// absent path proves nothing.
/// </summary>
internal sealed record InstallerRegistrationRead(IReadOnlySet<string> Packages, string? Problem)
{
    internal bool IsComplete => Problem is null;

    internal static InstallerRegistrationRead Complete(IEnumerable<string> packages)
        => new(new HashSet<string>(packages, StringComparer.OrdinalIgnoreCase), null);

    internal static InstallerRegistrationRead Incomplete(string problem)
        => new(new HashSet<string>(StringComparer.OrdinalIgnoreCase), problem);
}

/// <summary>Everything the orphaned-package check reads from the machine, so tests can supply their own.</summary>
internal sealed record InstallerCacheHost(
    string InstallerFolder,
    string BackupRoot,
    Func<InstallerRegistrationRead> ReadRegistry,
    Func<InstallerRegistrationRead> ReadInstallerApi,
    Func<string?> BusyReason,
    Func<bool> IsElevated,
    Func<DateTime> Now,
    bool RequireTrustedAcl)
{
    internal static InstallerCacheHost Windows => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer"),
        DataPaths.InstallerPackageBackups,
        WindowsInstallerRegistrations.ReadRegistry,
        WindowsInstallerRegistrations.ReadInstallerApi,
        WindowsInstallerRegistrations.BusyReason,
        () => UserIdentity.IsProcessElevated,
        () => DateTime.Now,
        RequireTrustedAcl: true);
}

/// <summary>What a scan found, and why the files can't be moved when they can't.</summary>
internal sealed record InstallerOrphanScan(IReadOnlyList<JunkFile> Files, string? BlockedReason);

/// <summary>
/// Cached .msi/.msp files in %WINDIR%\Installer that no product or patch
/// uses. A file is only offered for removal when two independent reads of
/// the registrations (the UserData registry values and the Windows
/// Installer API) both finish and agree, Windows Installer is idle and no
/// restart is pending. Removal moves the file to an administrator-owned
/// backup folder and records it, so a restore can put it back; nothing here
/// deletes a package.
/// </summary>
internal static class InstallerPackageCleaner
{
    internal const string Operation = "installer-package-backup";
    internal const string MovedOutcome = "MovedToBackup";
    internal static readonly TimeSpan MinimumAge = TimeSpan.FromDays(14);

    internal static InstallerOrphanScan Scan(InstallerCacheHost host)
    {
        var files = new List<JunkFile>();
        if (!Directory.Exists(host.InstallerFolder)) return new(files, null);

        var registry = host.ReadRegistry();
        var api = host.ReadInstallerApi();
        var referenced = new HashSet<string>(registry.Packages, StringComparer.OrdinalIgnoreCase);
        referenced.UnionWith(api.Packages);
        var cutoff = host.Now() - MinimumAge;

        try
        {
            foreach (var pattern in new[] { "*.msi", "*.msp" })
            {
                foreach (var file in Directory.EnumerateFiles(host.InstallerFolder, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var full = Path.GetFullPath(file);
                        if (referenced.Contains(full)) continue;
                        if (!SafetyGuard.IsWindowsInstallerPackagePath(full, host.InstallerFolder)) continue;

                        var info = new FileInfo(full);
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (info.LastWriteTime > cutoff) continue;
                        files.Add(new JunkFile { Path = full, Size = info.Length });
                    }
                    catch (Exception ex) { Log.Warn($"Windows Installer package scan failed for '{file}': {ex.Message}"); }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Windows Installer orphan scan failed: {ex.Message}");
            return new(files, "The Windows Installer folder couldn't be read completely.");
        }

        return new(files, BlockedReason(host, registry, api));
    }

    private static string? BlockedReason(
        InstallerCacheHost host,
        InstallerRegistrationRead registry,
        InstallerRegistrationRead api)
    {
        if (!host.IsElevated())
            return "Run DeepPurge as administrator to move them.";
        if (!registry.IsComplete)
            return $"The Windows Installer registry records couldn't be read completely ({registry.Problem}).";
        if (!api.IsComplete)
            return $"Windows Installer couldn't list every product and patch ({api.Problem}).";
        if (!registry.Packages.SetEquals(api.Packages))
        {
            var differ = registry.Packages.Count(p => !api.Packages.Contains(p)) +
                         api.Packages.Count(p => !registry.Packages.Contains(p));
            return $"The registry and Windows Installer disagree about {Plural.Of(differ, "cached package")}, so {(differ == 1 ? "it isn't" : "none of them are")} offered.";
        }
        return host.BusyReason();
    }

    /// <summary>
    /// Moves the chosen packages into a new backup folder after checking
    /// everything again: a product installed since the scan, a busy
    /// installer or a pending restart stops the whole batch.
    /// </summary>
    internal static List<DeletionResult> MoveToBackup(
        InstallerCacheHost host,
        IReadOnlyList<JunkFile> files,
        bool dryRun,
        CancellationToken ct)
    {
        var results = new List<DeletionResult>(files.Count);
        var fresh = Scan(host);
        var stillOrphaned = new HashSet<string>(fresh.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        string? runFolder = null;

        foreach (var file in files)
        {
            if (ct.IsCancellationRequested)
            {
                results.Add(new(file.Path, DeletionOutcomeKind.Cancelled, file.Size, Operation, "Cancellation requested."));
                break;
            }

            string full;
            try { full = Path.GetFullPath(file.Path); }
            catch { results.Add(Skipped(file, "The path is invalid.")); continue; }

            if (fresh.BlockedReason is { } blocked)
            {
                results.Add(Skipped(file, blocked));
                continue;
            }
            if (!stillOrphaned.Contains(full))
            {
                results.Add(Skipped(file, "It's no longer an unused, older package, so it stays."));
                continue;
            }
            if (!SafetyGuard.IsWindowsInstallerPackagePath(full, host.InstallerFolder) || SafetyGuard.IsReparsePoint(full))
            {
                results.Add(Skipped(file, "The path is protected or invalid."));
                continue;
            }

            var size = SafeLength(full, file.Size);
            if (dryRun)
            {
                results.Add(new(full, DeletionOutcomeKind.Preview, size, Operation,
                    "Would be moved to the installer package backup.", Recoverable: true));
                continue;
            }

            try
            {
                runFolder ??= CreateRunFolder(host);
                var destination = Path.Combine(runFolder, Path.GetFileName(full));
                File.Move(full, destination, overwrite: false);
                if (!DeletionManifest.RecordMovedToBackup(full, size, Operation, destination))
                {
                    // Deletion Recovery finds a moved package only through its
                    // record, so a move that can't be recorded is undone.
                    results.Add(PutBackUnrecorded(full, destination, size));
                    continue;
                }
                results.Add(new(full, DeletionOutcomeKind.MovedToBackup, size, Operation,
                    $"Moved to {destination}.", Recoverable: true));
            }
            catch (Exception ex)
            {
                results.Add(new(full, DeletionOutcomeKind.Failed, size, Operation, $"Move failed: {ex.Message}"));
            }
        }

        return results;
    }

    private static DeletionResult PutBackUnrecorded(string original, string destination, long size)
    {
        try
        {
            File.Move(destination, original, overwrite: false);
            return new(original, DeletionOutcomeKind.Failed, size, Operation,
                "Couldn't record the move in the deletion log, so the package was put back.");
        }
        catch (Exception ex)
        {
            Log.Error($"{original} was moved to {destination}, the deletion log couldn't record it and moving it back failed: {ex.Message}");
            return new(original, DeletionOutcomeKind.MovedToBackup, size, Operation,
                $"Moved to {destination}, but the deletion log couldn't record it and it couldn't be moved back ({ex.Message}). Copy it back from there by hand.",
                Recoverable: true);
        }
    }

    /// <summary>
    /// Puts a package the Junk Cleaner moved back where it came from. The
    /// record comes from the desktop user's deletion log, so both ends are
    /// checked: the copy must sit in a run folder of the trusted backup
    /// store and the original must be a top-level package path in the
    /// installer folder.
    /// </summary>
    internal static bool TryRestore(InstallerCacheHost host, DeletionEntry entry, bool dryRun, out string detail)
    {
        try
        {
            if (entry.BackupPath is not { Length: > 0 } backup ||
                !Path.IsPathFullyQualified(backup) ||
                !SafetyGuard.IsWindowsInstallerPackagePath(entry.Path, host.InstallerFolder))
            {
                detail = $"The record for this installer package isn't valid: {entry.Path}";
                return false;
            }

            var backupFull = Path.GetFullPath(backup);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(host.BackupRoot));
            var runFolder = Path.GetDirectoryName(backupFull);
            if (runFolder is null ||
                !string.Equals(Path.GetDirectoryName(runFolder), root, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(backupFull), Path.GetFileName(entry.Path), StringComparison.OrdinalIgnoreCase))
            {
                detail = $"The saved copy isn't in DeepPurge's installer package backup: {entry.Path}";
                return false;
            }
            if (File.Exists(entry.Path))
            {
                detail = $"Already exists (skipped): {entry.Path}";
                return false;
            }
            if (!File.Exists(backupFull) ||
                SafetyGuard.IsReparsePoint(backupFull) ||
                SafetyGuard.IsReparsePoint(runFolder) ||
                SafetyGuard.IsReparsePoint(root))
            {
                detail = $"The saved copy is gone: {entry.Path}";
                return false;
            }
            if (host.RequireTrustedAcl &&
                (!ScheduledExecutableStore.TryValidateDirectory(root, out var aclReason) ||
                 !ScheduledExecutableStore.TryValidateDirectory(runFolder, out aclReason)))
            {
                detail = $"The installer package backup isn't administrator-owned, so it isn't restored ({aclReason}): {entry.Path}";
                return false;
            }
            if (dryRun)
            {
                detail = $"[dry-run] Would move back from the installer package backup: {entry.Path}";
                return true;
            }

            File.Move(backupFull, entry.Path, overwrite: false);
            detail = $"Moved back from the installer package backup: {entry.Path}";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"Couldn't move back {entry.Path}: {ex.Message}";
            return false;
        }
    }

    private static string CreateRunFolder(InstallerCacheHost host)
    {
        var root = Path.GetFullPath(host.BackupRoot);
        var run = Path.Combine(root, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24]);
        if (host.RequireTrustedAcl)
        {
            var parent = Path.GetDirectoryName(root)
                ?? throw new InvalidOperationException($"{root} has no parent folder.");
            ScheduledExecutableStore.ProtectDirectory(parent);
            ScheduledExecutableStore.ProtectDirectory(root);
            ScheduledExecutableStore.ProtectDirectory(run);
        }
        else
        {
            Directory.CreateDirectory(run);
        }
        return run;
    }

    private static long SafeLength(string path, long fallback)
    {
        try { return new FileInfo(path).Length; }
        catch { return fallback; }
    }

    private static DeletionResult Skipped(JunkFile file, string reason)
        => new(file.Path, DeletionOutcomeKind.Skipped, file.Size, Operation, reason);
}

/// <summary>The two independent reads of Windows Installer's cached packages, plus its busy signals.</summary>
internal static class WindowsInstallerRegistrations
{
    private const string UserDataKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData";

    /// <summary>Every LocalPackage value under the UserData keys of HKLM and the signed-in user.</summary>
    internal static InstallerRegistrationRead ReadRegistry()
    {
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        try
        {
            using var key = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(UserDataKey);
            CollectLocalPackageValues(key, packages, problems, depth: 0);
        }
        catch (Exception ex) { problems.Add($"HKLM: {ex.Message}"); }

        try
        {
            using var key = UserContext.Current.Hive.OpenSubKey(UserDataKey);
            CollectLocalPackageValues(key, packages, problems, depth: 0);
        }
        catch (Exception ex) { problems.Add($"user hive: {ex.Message}"); }

        if (problems.Count > 0)
        {
            Log.Warn($"Windows Installer registry read was incomplete: {string.Join("; ", problems.Take(5))}");
            return InstallerRegistrationRead.Incomplete(problems[0]);
        }
        return InstallerRegistrationRead.Complete(packages);
    }

    private static void CollectLocalPackageValues(
        global::Microsoft.Win32.RegistryKey? key,
        HashSet<string> packages,
        List<string> problems,
        int depth)
    {
        if (key == null) return;
        if (depth > 10)
        {
            problems.Add($"{key.Name} is nested too deeply");
            return;
        }

        try
        {
            if (key.GetValue("LocalPackage") is string localPackage && localPackage.Length > 0)
                packages.Add(Path.GetFullPath(Environment.ExpandEnvironmentVariables(localPackage)));
        }
        catch (Exception ex)
        {
            problems.Add($"{key.Name}: {ex.Message}");
        }

        string[] subKeys;
        try { subKeys = key.GetSubKeyNames(); }
        catch (Exception ex)
        {
            problems.Add($"{key.Name}: {ex.Message}");
            return;
        }

        foreach (var subKeyName in subKeys)
        {
            try
            {
                using var subKey = key.OpenSubKey(subKeyName);
                CollectLocalPackageValues(subKey, packages, problems, depth + 1);
            }
            catch (Exception ex) { problems.Add($"{key.Name}\\{subKeyName}: {ex.Message}"); }
        }
    }

    private const uint ErrorSuccess = 0;
    private const uint ErrorMoreData = 234;
    private const uint ErrorNoMoreItems = 259;
    private const uint ErrorUnknownProperty = 1608;
    private const uint ContextMachine = 4;
    private const uint ContextAll = 7;
    private const uint PatchStateAll = 15;
    private const string AllUsers = "s-1-1-0";
    private const string LocalPackage = "LocalPackage";
    private const int EnumerationLimit = 100_000;

    /// <summary>
    /// The LocalPackage of every product and patch Windows Installer lists
    /// for all users. Any error other than "no more items" or "this product
    /// has no cached package" makes the read incomplete.
    /// </summary>
    internal static InstallerRegistrationRead ReadInstallerApi()
    {
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var productProblem = EnumerateProducts(packages);
            if (productProblem != null) return Incomplete(productProblem);
            var patchProblem = EnumeratePatches(packages);
            if (patchProblem != null) return Incomplete(patchProblem);
            return InstallerRegistrationRead.Complete(packages);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException)
        {
            return Incomplete($"msi.dll: {ex.Message}");
        }
    }

    private static InstallerRegistrationRead Incomplete(string problem)
    {
        Log.Warn($"Windows Installer API read was incomplete: {problem}");
        return InstallerRegistrationRead.Incomplete(problem);
    }

    private static string? EnumerateProducts(HashSet<string> packages)
    {
        for (uint index = 0; index < EnumerationLimit;)
        {
            var code = new StringBuilder(39);
            var sid = new StringBuilder(256);
            uint sidLength = (uint)sid.Capacity;
            var rc = MsiEnumProductsExW(null, AllUsers, ContextAll, index, code, out var context, sid, ref sidLength);
            if (rc == ErrorNoMoreItems) return null;
            if (rc == ErrorMoreData)
            {
                sid = new StringBuilder((int)sidLength + 1);
                sidLength = (uint)sid.Capacity;
                rc = MsiEnumProductsExW(null, AllUsers, ContextAll, index, code, out context, sid, ref sidLength);
            }
            if (rc != ErrorSuccess) return $"product enumeration stopped with error {rc}";

            var userSid = context == ContextMachine ? null : sid.ToString();
            var problem = AddPackage(packages, (StringBuilder? value, ref uint length) =>
                MsiGetProductInfoExW(code.ToString(), userSid, context, LocalPackage, value, ref length));
            if (problem != null) return $"product {code}: {problem}";
            index++;
        }
        return "product enumeration didn't end";
    }

    private static string? EnumeratePatches(HashSet<string> packages)
    {
        for (uint index = 0; index < EnumerationLimit;)
        {
            var patch = new StringBuilder(39);
            var product = new StringBuilder(39);
            var sid = new StringBuilder(256);
            uint sidLength = (uint)sid.Capacity;
            var rc = MsiEnumPatchesExW(null, AllUsers, ContextAll, PatchStateAll, index, patch, product, out var context, sid, ref sidLength);
            if (rc == ErrorNoMoreItems) return null;
            if (rc == ErrorMoreData)
            {
                sid = new StringBuilder((int)sidLength + 1);
                sidLength = (uint)sid.Capacity;
                rc = MsiEnumPatchesExW(null, AllUsers, ContextAll, PatchStateAll, index, patch, product, out context, sid, ref sidLength);
            }
            if (rc != ErrorSuccess) return $"patch enumeration stopped with error {rc}";

            var userSid = context == ContextMachine ? null : sid.ToString();
            var problem = AddPackage(packages, (StringBuilder? value, ref uint length) =>
                MsiGetPatchInfoExW(patch.ToString(), product.ToString(), userSid, context, LocalPackage, value, ref length));
            if (problem != null) return $"patch {patch}: {problem}";
            index++;
        }
        return "patch enumeration didn't end";
    }

    private delegate uint InfoReader(StringBuilder? value, ref uint length);

    private static string? AddPackage(HashSet<string> packages, InfoReader read)
    {
        var value = new StringBuilder(MaxPathChars);
        uint length = (uint)value.Capacity;
        var rc = read(value, ref length);
        if (rc == ErrorMoreData)
        {
            value = new StringBuilder((int)length + 1);
            length = (uint)value.Capacity;
            rc = read(value, ref length);
        }
        if (rc == ErrorUnknownProperty) return null; // advertised, nothing cached
        if (rc != ErrorSuccess) return $"LocalPackage read failed with error {rc}";
        var path = value.ToString();
        if (path.Length > 0) packages.Add(Path.GetFullPath(path));
        return null;
    }

    private const int MaxPathChars = 1024;

    /// <summary>
    /// Why a package shouldn't move right now: an install running (the
    /// _MSIExecute mutex is set), the Windows Installer service running and
    /// accepting shutdown (mid-install, or idling for a few minutes after
    /// one), an install left unfinished, or a restart Windows is waiting
    /// on. Null when it's clear.
    /// </summary>
    internal static string? BusyReason()
    {
        try
        {
            if (Mutex.TryOpenExisting(@"Global\_MSIExecute", out var mutex))
            {
                mutex.Dispose();
                return "Windows Installer is running an install right now. Try again when it's done.";
            }
        }
        catch (Exception ex)
        {
            return $"Windows Installer's busy flag couldn't be checked ({ex.Message}).";
        }

        try
        {
            using var service = new ServiceController("msiserver");
            service.Refresh();
            // The service also accepts shutdown for a few minutes after an
            // install while it idles, so this can only say "busy or just used".
            if (service.Status == ServiceControllerStatus.Running && service.CanShutdown)
                return "Windows Installer is busy or was just used. Try again in a few minutes.";
        }
        catch (Exception ex)
        {
            return $"The Windows Installer service couldn't be checked ({ex.Message}).";
        }

        try
        {
            using var inProgress = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\InProgress");
            if (inProgress != null)
                return "An earlier Windows Installer install didn't finish. Restart Windows first.";

            using var cbs = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
            using var wu = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
            using var session = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Session Manager");
            var renames = session?.GetValue("PendingFileRenameOperations") as string[];
            if (cbs != null || wu != null || renames?.Any(r => r.Length > 0) == true)
                return "Windows is waiting for a restart. Restart first, then scan again.";
        }
        catch (Exception ex)
        {
            return $"Pending restarts couldn't be checked ({ex.Message}).";
        }

        return null;
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiEnumProductsExW(
        string? szProductCode, string? szUserSid, uint dwContext, uint dwIndex,
        StringBuilder? szInstalledProductCode, out uint pdwInstalledContext,
        StringBuilder? szSid, ref uint pcchSid);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoExW(
        string szProductCode, string? szUserSid, uint dwContext, string szProperty,
        StringBuilder? lpValue, ref uint pcchValue);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiEnumPatchesExW(
        string? szProductCode, string? szUserSid, uint dwContext, uint dwFilter, uint dwIndex,
        StringBuilder? szPatchCode, StringBuilder? szTargetProductCode, out uint pdwTargetProductContext,
        StringBuilder? szTargetUserSid, ref uint pcchTargetUserSid);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetPatchInfoExW(
        string szPatchCode, string szProductCode, string? szUserSid, uint dwContext, string szProperty,
        StringBuilder? lpValue, ref uint pcchValue);
}
