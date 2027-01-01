using DeepPurge.Core.FileSystem;
using Xunit;
using Node = DeepPurge.Core.FileSystem.FastDiskAnalyzer.MftNode;

namespace DeepPurge.Tests;

public class FastDiskAnalyzerTests
{
    // Synthetic MFT: every reference carries a sequence number in its top
    // 16 bits, the way FSCTL_ENUM_USN_DATA reports them.
    private static Dictionary<ulong, Node> Volume()
    {
        const ulong root = 0x0005_0000_0000_0005;
        var nodes = new[]
        {
            new Node(root, root, ".", dir: true),
            new Node(0x0001_0000_0000_0100, root, "Users", dir: true),
            new Node(0x0002_0000_0000_0200, 0x0001_0000_0000_0100, "alice", dir: true),
            new Node(0x0003_0000_0000_0300, 0x0002_0000_0000_0200, "big.bin", dir: false) { SizeBytes = 100 },
            new Node(0x0001_0000_0000_0400, root, "Windows", dir: true),
            new Node(0x0007_0000_0000_0500, 0x0001_0000_0000_0400, "w.dll", dir: false) { SizeBytes = 50 },
            new Node(0x0001_0000_0000_0600, 0x0009_0000_0000_0999, "orphan.bin", dir: false) { SizeBytes = 70 },
        };
        return nodes.ToDictionary(n => n.Frn);
    }

    [Fact]
    public void Paths_resolve_to_the_drive_and_a_broken_chain_resolves_to_nothing()
    {
        var nodes = Volume();

        Assert.Equal(@"C:\Users\alice\big.bin", FastDiskAnalyzer.ResolvePath(nodes, nodes[0x300], @"C:\"));
        Assert.Equal(@"C:\Windows\w.dll", FastDiskAnalyzer.ResolvePath(nodes, nodes[0x500], @"C:\"));
        Assert.Equal("", FastDiskAnalyzer.ResolvePath(nodes, nodes[0x600], @"C:\"));
    }

    [Fact]
    public void Top_level_folders_get_their_sizes_and_the_root_itself_is_not_listed()
    {
        var folders = FastDiskAnalyzer.AggregateTopLevel(@"C:\", Volume());

        Assert.Equal(new[] { "Users", "Windows" }, folders.Select(f => f.Name));
        Assert.Equal(100, folders[0].SizeBytes);
        Assert.Equal(@"C:\Users", folders[0].Path);
        Assert.Equal(50, folders[1].SizeBytes);
    }
}
