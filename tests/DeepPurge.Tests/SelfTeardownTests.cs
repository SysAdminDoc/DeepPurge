using DeepPurge.Core.App;
using DeepPurge.Core.Schedule;
using Xunit;

namespace DeepPurge.Tests;

public sealed class SelfTeardownTests : IDisposable
{
    private const string UserSid = "S-1-5-21-1000-1001-1002-1004";
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "DeepPurgeTeardownTests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Teardown_previews_then_removes_and_keeps_undo_backups_until_asked()
    {
        var storeRoot = Path.Combine(_root, "ProgramData", "DeepPurge");
        var scheduled = Path.Combine(storeRoot, "ScheduledTasks");
        var cli = Path.Combine(scheduled, "v2", "0123456789ABCDEF", "DeepPurgeCli.exe");
        var logs = Path.Combine(storeRoot, "InstallerLogs");
        var registry = Path.Combine(storeRoot, "RegistryBackups");
        var drivers = Path.Combine(storeRoot, "DriverBackups");
        Touch(cli);
        Touch(Path.Combine(logs, "msi-uninstall.log"));
        Touch(Path.Combine(registry, "backup.json"));
        Directory.CreateDirectory(drivers);

        var backend = new FakeBackend();
        backend.Register(
            "Nightly",
            ScheduleManager.BuildTaskXml(
                new ScheduleJob("Nightly", ScheduleFrequency.Daily, DayOfWeek.Monday, 2, 30, "clean junk"),
                cli,
                UserSid),
            UserSid,
            ScheduleManager.BuildProtectedSecurityDescriptor(UserSid),
            "");
        var shellRegistered = true;
        var teardown = new SelfTeardown(
            new ScheduleManager(backend, new ScheduledExecutableStore(scheduled, requireTrustedAcl: false), UserSid),
            () => shellRegistered,
            () => { shellRegistered = false; return true; },
            storeRoot,
            scheduled,
            new[]
            {
                new SelfTeardown.Store("Scheduled CLI copies", scheduled, BacksUndo: false),
                new SelfTeardown.Store("Windows Installer logs", logs, BacksUndo: false),
                new SelfTeardown.Store("Install traces", Path.Combine(storeRoot, "InstallTraces"), BacksUndo: true),
                new SelfTeardown.Store("Registry backups", registry, BacksUndo: true),
                new SelfTeardown.Store("Driver backups", drivers, BacksUndo: true),
            });

        var preview = teardown.Run(dryRun: true, includeRollback: false);
        Assert.Equal(TeardownOutcome.WouldRemove, Outcome(preview, "Scheduled job \"Nightly\""));
        Assert.Equal(TeardownOutcome.WouldRemove, Outcome(preview, "Explorer menu entry"));
        Assert.Equal(TeardownOutcome.WouldRemove, Outcome(preview, "Scheduled CLI copies"));
        Assert.Equal(TeardownOutcome.WouldRemove, Outcome(preview, "Windows Installer logs"));
        Assert.Equal(TeardownOutcome.Kept, Outcome(preview, "Registry backups"));
        Assert.Equal(TeardownOutcome.WouldRemove, Outcome(preview, "Driver backups"));
        Assert.DoesNotContain(preview, step => step.Item == "Install traces");
        Assert.NotNull(backend.Get("Nightly"));
        Assert.True(shellRegistered);
        Assert.True(File.Exists(cli) && Directory.Exists(logs) && Directory.Exists(drivers));

        var removed = teardown.Run(dryRun: false, includeRollback: false);
        Assert.Equal(TeardownOutcome.Removed, Outcome(removed, "Scheduled job \"Nightly\""));
        Assert.Null(backend.Get("Nightly"));
        Assert.False(shellRegistered);
        Assert.False(Directory.Exists(scheduled));
        Assert.False(Directory.Exists(logs));
        Assert.False(Directory.Exists(drivers));
        Assert.Equal(TeardownOutcome.Kept, Outcome(removed, "Registry backups"));
        Assert.True(File.Exists(Path.Combine(registry, "backup.json")));

        var all = teardown.Run(dryRun: false, includeRollback: true);
        Assert.Equal(TeardownOutcome.Removed, Assert.Single(all).Outcome);
        Assert.False(Directory.Exists(storeRoot));
    }

    private static TeardownOutcome Outcome(IReadOnlyList<TeardownStep> steps, string item)
        => Assert.Single(steps, step => step.Item == item).Outcome;

    private static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, "MZ"u8.ToArray());
    }

    private sealed class FakeBackend : ITaskSchedulerBackend
    {
        private readonly Dictionary<string, TaskSchedulerTaskRecord> _records = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<TaskSchedulerTaskRecord> List() => _records.Values.ToList();

        public TaskSchedulerTaskRecord? Get(string name) => _records.GetValueOrDefault(name);

        public void Register(string name, string xml, string principalSid, string taskSecurityDescriptor, string folderSecurityDescriptor)
            => _records[name] = new TaskSchedulerTaskRecord(name, xml, taskSecurityDescriptor);

        public void Delete(string name) => _records.Remove(name);
    }
}
