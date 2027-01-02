using DeepPurge.Core.History;
using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public class RemovalHistoryTests : IDisposable
{
    private readonly string _testRoot;

    public RemovalHistoryTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), $"DeepPurge_Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_testRoot)) Directory.Delete(_testRoot, recursive: true); }
        catch { }
    }

    [Fact]
    public void A_restart_is_told_by_the_boot_id_first_and_the_boot_time_otherwise()
    {
        var recordedUtc = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var bootedBefore = new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc).Ticks;
        var bootedAfter = new DateTime(2027, 1, 1, 12, 30, 0, DateTimeKind.Utc).Ticks;
        var recorded = new BootStamp { BootId = "a", BootTimeUtcTicks = bootedBefore };

        // Same boot ID: no restart, even when a clock change moves the computed boot time past the record.
        Assert.False(BootIdentity.RestartedSince(recorded, recordedUtc, new BootStamp { BootId = "a", BootTimeUtcTicks = bootedAfter }));
        Assert.True(BootIdentity.RestartedSince(recorded, recordedUtc, new BootStamp { BootId = "b", BootTimeUtcTicks = bootedBefore }));

        // No boot ID: the boot time has to be clearly later than the record.
        var noId = new BootStamp { BootTimeUtcTicks = bootedBefore };
        Assert.False(BootIdentity.RestartedSince(noId, recordedUtc, new BootStamp { BootTimeUtcTicks = bootedBefore + TimeSpan.FromSeconds(1).Ticks }));
        Assert.False(BootIdentity.RestartedSince(noId, recordedUtc, new BootStamp { BootTimeUtcTicks = recordedUtc.AddSeconds(30).Ticks }));
        Assert.True(BootIdentity.RestartedSince(noId, recordedUtc, new BootStamp { BootTimeUtcTicks = bootedAfter }));
    }

    [Fact]
    public void A_locked_leftover_is_deleted_only_while_it_is_still_the_recorded_file()
    {
        var file = Path.Combine(_testRoot, "app.dll");
        File.WriteAllText(file, "same bytes");
        Assert.True(HandleBoundFileOperations.TryReadFileFacts(file, out var id, out var size, out var lastWrite));

        // Same name, size and content, but a different file: left alone.
        File.Delete(file);
        File.WriteAllText(file, "same bytes");
        File.SetLastWriteTimeUtc(file, new DateTime(lastWrite, DateTimeKind.Utc));
        Assert.Equal(IdentityDeleteOutcome.Replaced,
            HandleBoundFileOperations.DeleteFileIfIdentityMatches(file, id, size, lastWrite, "test", out _));
        Assert.True(File.Exists(file));

        Assert.True(HandleBoundFileOperations.TryReadFileFacts(file, out var newId, out var newSize, out var newWrite));
        File.SetAttributes(file, FileAttributes.ReadOnly);
        Assert.Equal(IdentityDeleteOutcome.Deleted,
            HandleBoundFileOperations.DeleteFileIfIdentityMatches(file, newId, newSize, newWrite, "test", out var reason));
        Assert.Equal("", reason);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Two_snapshots_give_added_updated_and_removed_programs()
    {
        var before = new List<ProgramIdentity>
        {
            Entry("Kept", "1.0", @"HKLM\U\{kept}"),
            Entry("Patched", "1.0", @"HKLM\U\{patched}"),
            Entry("Tool 2.0", "2.0", @"HKLM\U\{old-code}", "Acme"),
            Entry("Gone", "1.0", @"HKLM\U\{gone}"),
        };
        var after = new List<ProgramIdentity>
        {
            Entry("Kept", "1.0", @"HKLM\U\{kept}"),
            Entry("Patched", "1.1", @"HKLM\U\{patched}"),
            // A major upgrade under a new product code is an update, not a removal and an addition.
            Entry("Tool 3.0", "3.0", @"HKLM\U\{new-code}", "Acme"),
            Entry("Fresh", "1.0", @"HKLM\U\{fresh}"),
        };

        var diff = InventoryDiff.Compare(before, after);

        Assert.Equal(new[] { "Fresh" }, diff.Added.Select(p => p.DisplayName));
        Assert.Equal(new[] { "Gone" }, diff.Removed.Select(p => p.DisplayName));
        Assert.Equal(new[] { "Patched 1.0>1.1", "Tool 2.0 2.0>3.0" },
            diff.Updated.Select(u => $"{u.Before.DisplayName} {u.Before.DisplayVersion}>{u.After.DisplayVersion}").OrderBy(s => s));
    }

    [Fact]
    public void A_removed_program_is_reported_back_only_after_a_refresh_saw_it_gone()
    {
        var store = new RemovalHistoryStore(Path.Combine(_testRoot, "history"), requireTrustedAcl: false);
        var removed = Program("Player", @"HKLM\U\{player}");
        var twin = Program("Player", @"HKLM\U\{player-other-user}");
        var boot = new BootStamp { BootId = "boot-1" };
        var t0 = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(store.RecordRemoval(removed, 3010, ScanMode.Moderate, t0, boot));
        Assert.Empty(store.ReadyToFinish(boot, t0.AddMinutes(1)));
        var ready = Assert.Single(store.ReadyToFinish(new BootStamp { BootId = "boot-2" }, t0.AddMinutes(5)));
        Assert.Equal("Player", ready.Program.DisplayName);

        // Still present (a second copy with the same name and publisher): never confirmed gone, so no "came back".
        Assert.Empty(store.Reconcile(new[] { twin }, inventoryComplete: true, t0.AddMinutes(6)).Notes);

        var record = ready.Id;
        Assert.NotNull(store.FinishPending(record, _ => (LockedLeftoverOutcome.Deleted, "")));
        Assert.Empty(store.Reconcile(Array.Empty<InstalledProgram>(), inventoryComplete: true, t0.AddMinutes(7)).Notes);

        var back = Program("Player", @"HKLM\U\{player}");
        var note = Assert.Single(store.Reconcile(new[] { back }, inventoryComplete: true, t0.AddDays(2)).Notes);
        Assert.Same(back, note.Program);
        Assert.True(note.CameBack);
        Assert.StartsWith("Came back after removal on ", note.Note);
    }

    private static ProgramIdentity Entry(string name, string version, string key, string publisher = "Vendor") => new()
    {
        DisplayName = name,
        DisplayVersion = version,
        RegistryPath = key,
        Publisher = publisher,
    };

    private static InstalledProgram Program(string name, string key) => new()
    {
        DisplayName = name,
        Publisher = "Vendor",
        DisplayVersion = "1.0",
        RegistryPath = key,
    };
}
