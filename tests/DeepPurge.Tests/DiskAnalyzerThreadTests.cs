using DeepPurge.Core.FileSystem;
using Xunit;

namespace DeepPurge.Tests;

public sealed class DiskAnalyzerThreadTests
{
    [Fact]
    public void A_spinning_drive_gets_two_walk_threads_and_others_keep_the_usual_count()
    {
        var usual = Math.Min(Environment.ProcessorCount, 8);
        Assert.Equal(2, FastDiskAnalyzer.WalkThreads(seekPenalty: true));
        Assert.Equal(usual, FastDiskAnalyzer.WalkThreads(seekPenalty: false));
        Assert.Equal(usual, FastDiskAnalyzer.WalkThreads(seekPenalty: null));

        // A network path can't be asked, and the system drive answers without throwing.
        Assert.Null(FastDiskAnalyzer.HasSeekPenalty(@"\\server\share\folder"));
        var system = FastDiskAnalyzer.HasSeekPenalty(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Assert.Equal(system == true ? 2 : usual, FastDiskAnalyzer.WalkThreads(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
    }
}
