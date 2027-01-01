using DeepPurge.Core.FileSystem;
using Xunit;

namespace DeepPurge.Tests;

public class DiskSpaceAnalyzerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "deeppurge-disk-tests-" + Guid.NewGuid().ToString("N"));

    public DiskSpaceAnalyzerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Junctions_are_not_walked_by_large_files_or_folder_sizes()
    {
        var scanned = Path.Combine(_root, "scan");
        var real = Path.Combine(scanned, "real");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(real);
        Directory.CreateDirectory(outside);
        var big = Path.Combine(real, "big.bin");
        File.WriteAllBytes(big, new byte[64 * 1024]);
        File.WriteAllBytes(Path.Combine(outside, "elsewhere.bin"), new byte[128 * 1024]);
        TestJunction.Create(Path.Combine(real, "link"), outside);
        TestJunction.Create(Path.Combine(scanned, "toplink"), outside);

        var large = DiskSpaceAnalyzer.FindLargeFiles(scanned, minSizeBytes: 32 * 1024);
        Assert.Equal(new[] { big }, large.Select(f => f.Path));

        var folder = Assert.Single(DiskSpaceAnalyzer.AnalyzeFolder(scanned));
        Assert.Equal(real, folder.Path);
        Assert.Equal(64 * 1024, folder.SizeBytes);
    }
}
