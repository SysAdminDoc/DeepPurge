using System.Text;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public class RecycleBinRestorerTests
{
    private static byte[] InfoV2(string originalPath, long size, DateTime deletedUtc)
    {
        var path = Encoding.Unicode.GetBytes(originalPath + "\0");
        var bytes = new byte[28 + path.Length];
        BitConverter.GetBytes(2L).CopyTo(bytes, 0);
        BitConverter.GetBytes(size).CopyTo(bytes, 8);
        BitConverter.GetBytes(deletedUtc.ToFileTimeUtc()).CopyTo(bytes, 16);
        BitConverter.GetBytes(originalPath.Length + 1).CopyTo(bytes, 24);
        path.CopyTo(bytes, 28);
        return bytes;
    }

    [Fact]
    public void Restores_the_newest_recycled_copy_and_refuses_to_overwrite()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "recycle-tests", Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(root, "bin");
        var original = Path.Combine(root, "home", "notes.txt");
        Directory.CreateDirectory(bin);
        try
        {
            File.WriteAllBytes(Path.Combine(bin, "$IOLD001.txt"), InfoV2(original, 3, DateTime.UtcNow.AddDays(-2)));
            File.WriteAllText(Path.Combine(bin, "$ROLD001.txt"), "old");
            File.WriteAllBytes(Path.Combine(bin, "$INEW002.txt"), InfoV2(original, 3, DateTime.UtcNow));
            File.WriteAllText(Path.Combine(bin, "$RNEW002.txt"), "new");

            var parsed = RecycleBinRestorer.ParseInfoFile(File.ReadAllBytes(Path.Combine(bin, "$INEW002.txt")));
            Assert.Equal(original, parsed?.OriginalPath);

            Assert.Equal(RecycleRestoreOutcome.Restored, RecycleBinRestorer.TryRestore(original, bin, out _));
            Assert.Equal("new", File.ReadAllText(original));
            Assert.False(File.Exists(Path.Combine(bin, "$INEW002.txt")));

            // The older copy is still recycled, but the path is taken now.
            Assert.Equal(RecycleRestoreOutcome.Refused, RecycleBinRestorer.TryRestore(original, bin, out var reason));
            Assert.Contains("already exists", reason);

            File.Delete(original);
            File.Delete(Path.Combine(bin, "$IOLD001.txt"));
            Assert.Equal(RecycleRestoreOutcome.NotFound, RecycleBinRestorer.TryRestore(original, bin, out _));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_recorded_delete_gets_back_the_copy_it_recycled_not_a_newer_one()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "recycle-tests", Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(root, "bin");
        var original = Path.Combine(root, "home", "notes.txt");
        Directory.CreateDirectory(bin);
        var monday = DateTime.UtcNow.AddDays(-1);
        try
        {
            File.WriteAllBytes(Path.Combine(bin, "$IMON001.txt"), InfoV2(original, 6, monday.AddSeconds(2)));
            File.WriteAllText(Path.Combine(bin, "$RMON001.txt"), "monday");
            File.WriteAllBytes(Path.Combine(bin, "$ITUE002.txt"), InfoV2(original, 7, DateTime.UtcNow));
            File.WriteAllText(Path.Combine(bin, "$RTUE002.txt"), "tuesday");

            // The manifest kept Monday's time, stored without a kind.
            var recorded = DateTime.SpecifyKind(monday, DateTimeKind.Unspecified);
            Assert.Equal(RecycleRestoreOutcome.Restored, RecycleBinRestorer.TryRestore(original, bin, out _, recorded));
            Assert.Equal("monday", File.ReadAllText(original));
            Assert.True(File.Exists(Path.Combine(bin, "$RTUE002.txt")));

            // A delete nothing in the bin matches restores nothing, even though a copy of the path is there.
            File.Delete(original);
            Assert.Equal(RecycleRestoreOutcome.NotFound,
                RecycleBinRestorer.TryRestore(original, bin, out var reason, monday.AddHours(-3)));
            Assert.Contains("that delete", reason);
            Assert.False(File.Exists(original));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
