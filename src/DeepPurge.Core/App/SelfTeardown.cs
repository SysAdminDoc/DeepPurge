using DeepPurge.Core.Safety;
using DeepPurge.Core.Schedule;
using DeepPurge.Core.Shell;

namespace DeepPurge.Core.App;

public enum TeardownOutcome
{
    WouldRemove,
    Removed,
    Kept,
    Failed,
}

public sealed record TeardownStep(string Item, TeardownOutcome Outcome, string Detail);

/// <summary>
/// Takes off what DeepPurge leaves outside its own folder: its scheduled
/// jobs, the Explorer menu entry and the stores in ProgramData. Deleting the
/// portable download leaves all of that behind. Stores that still hold
/// backups for changes you can undo stay unless the caller asks for them.
/// Settings and logs in the data folder are never touched.
/// </summary>
public sealed class SelfTeardown
{
    internal sealed record Store(string Name, string Path, bool BacksUndo);

    private readonly ScheduleManager _schedules;
    private readonly Func<bool> _shellRegistered;
    private readonly Func<bool> _unregisterShell;
    private readonly string _storeRoot;
    private readonly string _scheduledExecutables;
    private readonly IReadOnlyList<Store> _stores;

    internal SelfTeardown(
        ScheduleManager schedules,
        Func<bool> shellRegistered,
        Func<bool> unregisterShell,
        string storeRoot,
        string scheduledExecutables,
        IReadOnlyList<Store> stores)
    {
        _schedules = schedules;
        _shellRegistered = shellRegistered;
        _unregisterShell = unregisterShell;
        _storeRoot = Path.GetFullPath(storeRoot);
        _scheduledExecutables = Path.GetFullPath(scheduledExecutables);
        _stores = stores;
    }

    public static SelfTeardown Production => new(
        new ScheduleManager(),
        ShellExtensionRegistrar.IsRegistered,
        ShellExtensionRegistrar.Unregister,
        DataPaths.ProgramDataRoot,
        DataPaths.ScheduledTaskExecutables,
        new[]
        {
            new Store("Scheduled CLI copies", DataPaths.ScheduledTaskExecutables, BacksUndo: false),
            new Store("Cleaner approvals", DataPaths.CleanerApprovals, BacksUndo: false),
            new Store("Windows Installer logs", DataPaths.InstallerLogs, BacksUndo: false),
            new Store("Removal history", DataPaths.RemovalHistory, BacksUndo: false),
            new Store("Install traces", DataPaths.InstallTraces, BacksUndo: true),
            new Store("Service start history", DataPaths.ServiceStartHistory, BacksUndo: true),
            new Store("Registry backups", DataPaths.RegistryBackups, BacksUndo: true),
            new Store("Driver backups", DataPaths.DriverBackups, BacksUndo: true),
            new Store("Installer package backups", DataPaths.InstallerPackageBackups, BacksUndo: true),
        });

    public IReadOnlyList<TeardownStep> Run(bool dryRun, bool includeRollback)
    {
        var steps = new List<TeardownStep>();
        var jobsRemain = RemoveJobs(steps, dryRun);

        if (_shellRegistered())
        {
            steps.Add(dryRun
                ? new TeardownStep("Explorer menu entry", TeardownOutcome.WouldRemove, "\"Uninstall with DeepPurge\" on .exe files")
                : _unregisterShell()
                    ? new TeardownStep("Explorer menu entry", TeardownOutcome.Removed, "\"Uninstall with DeepPurge\" on .exe files")
                    : new TeardownStep("Explorer menu entry", TeardownOutcome.Failed, "The menu entry couldn't be removed; see DeepPurge's log."));
        }

        foreach (var store in _stores)
        {
            var path = Path.GetFullPath(store.Path);
            if (!Directory.Exists(path)) continue;

            if (jobsRemain && path.Equals(_scheduledExecutables, StringComparison.OrdinalIgnoreCase))
            {
                steps.Add(new TeardownStep(store.Name, TeardownOutcome.Kept, "Scheduled jobs that weren't removed still run from it."));
                continue;
            }
            if (store.BacksUndo && !includeRollback)
            {
                var files = CountFiles(path);
                if (files != 0)
                {
                    steps.Add(new TeardownStep(
                        store.Name,
                        TeardownOutcome.Kept,
                        files < 0
                            ? "It couldn't be read, so it was kept in case it backs changes you can undo."
                            : $"{DeepPurge.Core.Diagnostics.Plural.Of(files, "file")} {(files == 1 ? "backs" : "back")} changes you can still undo. Add --include-rollback to remove them."));
                    continue;
                }
            }

            if (dryRun)
                steps.Add(new TeardownStep(store.Name, TeardownOutcome.WouldRemove, path));
            else if (HandleBoundFileOperations.DeleteDirectoryTreeWithinScope(path, _storeRoot, out var reason))
                steps.Add(new TeardownStep(store.Name, TeardownOutcome.Removed, path));
            else
                steps.Add(new TeardownStep(store.Name, TeardownOutcome.Failed, reason));
        }

        if (!dryRun && Directory.Exists(_storeRoot) &&
            !Directory.EnumerateFileSystemEntries(_storeRoot).Any() &&
            Path.GetDirectoryName(_storeRoot) is { } parent)
            HandleBoundFileOperations.DeleteDirectoryTreeWithinScope(_storeRoot, parent, out _);

        return steps;
    }

    /// <summary>Returns true when any job is left, listing failures included.</summary>
    private bool RemoveJobs(List<TeardownStep> steps, bool dryRun)
    {
        List<ScheduledJobInfo> jobs;
        try { jobs = _schedules.ListJobsOrThrow(); }
        catch (Exception ex)
        {
            steps.Add(new TeardownStep("Scheduled jobs", TeardownOutcome.Failed, $"They couldn't be listed: {ex.Message}"));
            return true;
        }

        var remain = false;
        foreach (var job in jobs)
        {
            var result = _schedules.DeleteJobDetailed(job.Name, dryRun);
            var outcome = result.Outcome switch
            {
                AdministrativeMutationOutcome.Preview => TeardownOutcome.WouldRemove,
                AdministrativeMutationOutcome.Changed => TeardownOutcome.Removed,
                _ => TeardownOutcome.Failed,
            };
            remain |= outcome == TeardownOutcome.Failed;
            steps.Add(new TeardownStep($"Scheduled job \"{job.Name}\"", outcome, result.Reason ?? job.TaskPath));
        }
        return remain;
    }

    private static int CountFiles(string path)
    {
        try
        {
            return Directory.EnumerateFiles(path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                // An unreadable folder has to count as "unknown", not empty.
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }
}
