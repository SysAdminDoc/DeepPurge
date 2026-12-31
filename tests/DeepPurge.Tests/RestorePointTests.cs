using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public class RestorePointTests
{
    private sealed class FakeApi : IRestorePointApi
    {
        public readonly List<(long Sequence, DateTime Created)> Points = new();
        public bool CreateOnBegin = true;
        public int BeginType;
        public readonly List<(long Sequence, bool Cancel)> Ends = new();

        public bool Begin(string description, int restorePointType, out long sequence, out int status)
        {
            BeginType = restorePointType;
            sequence = 41;
            status = 0;
            if (CreateOnBegin) Points.Add((41, DateTime.Now));
            return true;
        }

        public void End(long sequence, bool cancel) => Ends.Add((sequence, cancel));

        public IReadOnlyList<(long Sequence, DateTime Created)> List() => Points.ToList();
    }

    [Fact]
    public void Uninstall_point_is_ended_after_a_change_and_cancelled_when_nothing_ran()
    {
        var api = new FakeApi();
        using (RestorePointManager.UseApiForTests(api))
        {
            var begun = RestorePointManager.BeginForUninstall("Before uninstalling Foo");
            Assert.Equal(RestorePointOutcome.Created, begun.Outcome);
            Assert.Equal(RestorePointManager.APPLICATION_UNINSTALL, api.BeginType);

            var done = RestorePointManager.Complete(begun, systemChanged: true);
            Assert.Equal((41L, false), Assert.Single(api.Ends));
            Assert.True(done.Covered);
            Assert.Contains("#41", done.Summary);

            api.Ends.Clear();
            api.Points.Clear();
            var cancelled = RestorePointManager.Complete(
                RestorePointManager.BeginForUninstall("Before uninstalling Bar"), systemChanged: false);
            Assert.Equal((41L, true), Assert.Single(api.Ends));
            Assert.False(cancelled.Covered);
            Assert.True(cancelled.WasCancelled);

            // Windows skipped a new point because one was made an hour ago.
            api.Points.Clear();
            api.Points.Add((7, DateTime.Now.AddHours(-1)));
            api.CreateOnBegin = false;
            var reused = RestorePointManager.CreateRestorePoint("Manual");
            Assert.Equal(RestorePointOutcome.ReusedRecent, reused.Outcome);
            Assert.Equal(7, reused.SequenceNumber);
        }
    }

    private sealed class UnreadableListApi : IRestorePointApi
    {
        public bool Begin(string description, int restorePointType, out long sequence, out int status)
        {
            sequence = 5;
            status = 0;
            return true;
        }

        public void End(long sequence, bool cancel) { }

        public IReadOnlyList<(long Sequence, DateTime Created)> List()
            => throw new InvalidOperationException("Invalid class");
    }

    [Fact]
    public void Unreadable_restore_point_list_is_reported_as_unconfirmed()
    {
        using (RestorePointManager.UseApiForTests(new UnreadableListApi()))
        {
            var point = RestorePointManager.CreateRestorePoint("Manual");
            Assert.False(point.Covered);
            Assert.Contains("couldn't be read", point.Reason);
        }
    }

    [Fact]
    public void Batch_point_waits_for_the_first_program_whose_uninstaller_ran()
    {
        var batch = new BatchRestorePoint(wanted: true);
        var created = new RestorePointResult(RestorePointOutcome.Created, 9, DateTime.Now, "");

        // First program refused before any restore point was started.
        batch.Observe(new UninstallResult { Success = false });
        Assert.True(batch.Needed);

        // Second program's uninstaller never ran, so its point was cancelled.
        batch.Observe(new UninstallResult { RestorePoint = RestorePointResult.None("cancelled") with { WasCancelled = true } });
        Assert.True(batch.Needed);

        batch.Observe(new UninstallResult { Success = true, RestorePoint = created });
        Assert.False(batch.Needed);

        var later = new UninstallResult { Success = true };
        batch.Observe(later);
        Assert.Same(created, later.RestorePoint);
    }
}
