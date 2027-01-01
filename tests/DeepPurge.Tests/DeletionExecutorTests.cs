using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public sealed class DeletionExecutorTests
{
    [Fact]
    public void Preview_does_not_mutate_or_write_manifest()
    {
        var root = CreateTempDirectory();
        var file = Path.Combine(root, "preview.txt");
        var manifest = Path.Combine(root, "manifest.jsonl");
        File.WriteAllText(file, "preview");

        try
        {
            using var scope = DeletionManifest.UseManifestPathForTests(manifest);
            var result = new DeletionExecutor().Execute(
                new DeletionRequest(file, ExpectedSizeBytes: 7, Operation: "test-preview"),
                DeleteOptions.Preview);

            Assert.Equal(DeletionOutcomeKind.Preview, result.Outcome);
            Assert.True(File.Exists(file));
            Assert.False(File.Exists(manifest));

            var summary = new DeletionBatchResult(new[] { result }, DryRun: true).Summary;
            Assert.Equal(1, summary.ItemsDeleted);
            Assert.Equal(0, summary.ItemsConfirmed);
            Assert.Equal(7, summary.BytesPlanned);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void Permanent_success_is_confirmed_and_not_recoverable()
    {
        var root = CreateTempDirectory();
        var file = Path.Combine(root, "permanent.txt");
        var manifest = Path.Combine(root, "manifest.jsonl");
        File.WriteAllText(file, "permanent");

        try
        {
            using var scope = DeletionManifest.UseManifestPathForTests(manifest);
            var result = new DeletionExecutor().Execute(
                new DeletionRequest(file, Operation: "test-permanent"),
                new DeleteOptions(UseRecycleBin: false));

            Assert.Equal(DeletionOutcomeKind.PermanentlyDeleted, result.Outcome);
            Assert.True(result.IsConfirmed);
            Assert.False(result.Recoverable);
            Assert.False(File.Exists(file));

            var entries = DeletionManifest.LoadManifest(DateTime.UtcNow);
            var entry = Assert.Single(entries);
            Assert.Equal("test-permanent", entry.Operation);
            Assert.Equal("PermanentlyDeleted", entry.Outcome);
            Assert.False(entry.Recoverable);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void Missing_and_cancelled_items_are_not_counted_as_deleted()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"deeppurge-missing-{Guid.NewGuid():N}.tmp");
        var request = new DeletionRequest(missing, Operation: "test-missing");
        var executor = new DeletionExecutor();

        var skipped = executor.Execute(request, new DeleteOptions(UseRecycleBin: false));
        var cancelled = executor.Execute(
            request,
            new DeleteOptions(UseRecycleBin: false),
            new CancellationToken(canceled: true));

        Assert.Equal(DeletionOutcomeKind.Skipped, skipped.Outcome);
        Assert.Equal(DeletionOutcomeKind.Cancelled, cancelled.Outcome);
        var summary = DeleteSummary.FromResults(new[] { skipped, cancelled }, dryRun: false);
        Assert.Equal(0, summary.ItemsDeleted);
        Assert.Equal(2, summary.ItemsSkipped);
        Assert.True(summary.HasFailures);
    }

    [Fact]
    public void Queued_is_available_but_is_not_a_success()
    {
        var queued = DeletionResult.Queued(
            @"C:\Temp\queued.tmp",
            operation: "test-queue");

        Assert.Equal(DeletionOutcomeKind.Queued, queued.Outcome);
        Assert.False(queued.IsConfirmed);
        Assert.False(queued.IsPreview);
    }

    [Fact]
    public void Cancelled_recycle_leaves_the_file_and_never_deletes_another_way()
    {
        var root = CreateTempDirectory();
        var file = Path.Combine(root, "cancelled.txt");
        var manifest = Path.Combine(root, "manifest.jsonl");
        File.WriteAllText(file, "cancelled");
        var engine = new FakeRecycleEngine(_ => new RecycleEngineReport(
            PerformResult: unchecked((int)0x80270000), Aborted: true, RefusedPermanentDelete: false,
            PostDeleteSeen: false, DeleteResult: 0, NewItemMissing: false));

        try
        {
            using var scope = DeletionManifest.UseManifestPathForTests(manifest);
            using var fake = RecycleBinOperation.UseEngineForTests(engine);
            var result = new DeletionExecutor().Execute(
                new DeletionRequest(file, Operation: "test-recycle"),
                new DeleteOptions(UseRecycleBin: true));

            Assert.Equal(DeletionOutcomeKind.Failed, result.Outcome);
            Assert.Equal(1, engine.Calls);
            Assert.True(File.Exists(file));
            Assert.False(File.Exists(manifest));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void Shell_delete_that_leaves_no_recycle_bin_item_is_recorded_as_permanent()
    {
        var root = CreateTempDirectory();
        var file = Path.Combine(root, "nuked.txt");
        var manifest = Path.Combine(root, "manifest.jsonl");
        File.WriteAllText(file, "nuked");
        var engine = new FakeRecycleEngine(path =>
        {
            File.Delete(path);
            return new RecycleEngineReport(
                PerformResult: 0, Aborted: false, RefusedPermanentDelete: false,
                PostDeleteSeen: true, DeleteResult: 0, NewItemMissing: true);
        });

        try
        {
            using var scope = DeletionManifest.UseManifestPathForTests(manifest);
            using var fake = RecycleBinOperation.UseEngineForTests(engine);
            var result = new DeletionExecutor().Execute(
                new DeletionRequest(file, Operation: "test-recycle"),
                new DeleteOptions(UseRecycleBin: true));

            Assert.Equal(DeletionOutcomeKind.PermanentlyDeleted, result.Outcome);
            Assert.True(result.IsConfirmed);
            Assert.False(result.Recoverable);
            var entry = Assert.Single(DeletionManifest.LoadManifest(DateTime.UtcNow));
            Assert.Equal("PermanentlyDeleted", entry.Outcome);
            Assert.False(entry.Recoverable);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void Shell_success_codes_with_a_recycle_bin_item_count_as_recycled()
    {
        // A real recycle on Windows 11 reports 0x00270008
        // (COPYENGINE_S_DONT_PROCESS_CHILDREN) to PostDeleteItem, not S_OK.
        var report = new RecycleEngineReport(
            PerformResult: 0, Aborted: false, RefusedPermanentDelete: false,
            PostDeleteSeen: true, DeleteResult: 0x00270008, NewItemMissing: false);

        var outcome = RecycleBinOperation.Classify(report, targetStillExists: false, () => false, out _);

        Assert.Equal(RecycleOutcome.Recycled, outcome);
    }

    [Fact]
    public void Locations_the_recycle_bin_cannot_take_are_refused()
    {
        Func<bool, string, string, int?> none = (_, _, _) => null;
        Func<bool, string, string, int?> oneGigBin = (_, _, name) => name == "MaxCapacity" ? 1024 : 0;

        Assert.False(RecycleBinCapacity.CanRecycle(@"\\server\share\a.txt", 10, _ => DriveType.Fixed, _ => null, none, out _));
        Assert.False(RecycleBinCapacity.CanRecycle(@"E:\a.txt", 10, _ => DriveType.Removable, _ => null, none, out _));
        Assert.False(RecycleBinCapacity.CanRecycle(@"D:\big.iso", 3L << 30, _ => DriveType.Fixed, _ => "{v}", oneGigBin, out var reason));
        Assert.Contains("larger", reason);
        Assert.True(RecycleBinCapacity.CanRecycle(@"D:\small.txt", 10, _ => DriveType.Fixed, _ => "{v}", oneGigBin, out _));
    }

    private sealed class FakeRecycleEngine(Func<string, RecycleEngineReport> run) : IRecycleEngine
    {
        public int Calls { get; private set; }

        public RecycleEngineReport Recycle(string path)
        {
            Calls++;
            return run(path);
        }
    }

    private static string CreateTempDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"deeppurge-executor-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch { /* test cleanup is best effort */ }
    }
}
