using System.Runtime.InteropServices;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.FileSystem;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public sealed class HardLinkTests
{
    [Fact]
    public async Task Hard_links_are_one_file_for_secure_delete_and_duplicates()
    {
        var root = Path.Combine(Path.GetTempPath(), $"deeppurge-hardlink-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var original = Path.Combine(root, "original.bin");
        var link = Path.Combine(root, "link.bin");
        var content = new byte[8 * 1024];
        new Random(7).NextBytes(content);
        File.WriteAllBytes(original, content);
        Assert.True(CreateHardLinkW(link, original, IntPtr.Zero), $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");

        try
        {
            using var manifest = DeletionManifest.UseManifestPathForTests(Path.Combine(root, "manifest.jsonl"));

            // Only hard links: no duplicate group, no wasted space.
            var groups = await new DuplicateFinder().FindAsync(new[] { root }, minBytes: 1);
            Assert.Empty(groups);

            // Secure delete of one link is refused and the data survives.
            Assert.False(HandleBoundFileOperations.SecureDeleteFile(link, "test-secure", out var reason));
            Assert.Contains("hard links", reason);
            Assert.Equal(content, File.ReadAllBytes(original));
            Assert.True(File.Exists(link));

            // A real copy is still a duplicate, counted once against the linked pair.
            var copy = Path.Combine(root, "copy.bin");
            File.WriteAllBytes(copy, content);
            groups = await new DuplicateFinder().FindAsync(new[] { root }, minBytes: 1);
            var group = Assert.Single(groups);
            Assert.Equal(2, group.Paths.Count);
            Assert.Equal(content.Length, group.WastedBytes);

            // A plain delete of one link is allowed and leaves the other name intact.
            Assert.True(HandleBoundFileOperations.DeleteFile(link, "test-delete", out reason), reason);
            Assert.Equal(content, File.ReadAllBytes(original));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch { /* test cleanup is best effort */ }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);
}
