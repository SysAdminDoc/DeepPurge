using DeepPurge.Core.FileSystem;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public class JunkReportOnlyTests
{
    [Fact]
    public void Files_the_delete_pass_refuses_are_listed_but_never_selected_or_counted()
    {
        var blockedOnly = new JunkCategory
        {
            Name = "Orphaned Package Cache",
            Description = "Installer caches",
            Files = { new JunkFile { Path = @"C:\ProgramData\Package Cache\{A}", Size = 300, IsDirectory = true } },
        };
        var mixed = new JunkCategory
        {
            Name = "Log Files",
            Description = "Logs",
            Files =
            {
                new JunkFile { Path = @"C:\Windows\Logs\a.log", Size = 10 },
                new JunkFile { Path = @"C:\Windows\Panther\b.log", Size = 20 },
            },
        };

        var result = JunkFilesCleaner.SplitReportOnly(
            new List<JunkCategory> { blockedOnly, mixed },
            path => path.StartsWith(@"C:\Windows\Logs\", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(new[] { "Orphaned Package Cache", "Log Files", "Log Files (report only)" }, result.Select(c => c.Name));
        Assert.True(result[0].IsReportOnly);
        result[0].IsSelected = true;
        Assert.False(result[0].IsSelected);
        Assert.Equal(0, result[0].ReclaimableSize);
        Assert.Equal(300, result[0].TotalSize);
        Assert.Contains("Report only", result[0].Description);

        Assert.False(result[1].IsReportOnly);
        Assert.Equal(10, result[1].ReclaimableSize);
        Assert.Equal(20, result[2].TotalSize);
        Assert.Equal(0, result[2].ReclaimableSize);
        Assert.Equal(10, result.Sum(c => c.ReclaimableSize));
    }

    [Fact]
    public void The_full_crash_dump_is_the_only_file_allowed_straight_under_Windows()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        Assert.True(SafetyGuard.IsJunkPathSafeToDelete(Path.Combine(windows, "MEMORY.DMP")));
        Assert.False(SafetyGuard.IsJunkPathSafeToDelete(Path.Combine(windows, "MEMORY.DMP.bak")));
        Assert.False(SafetyGuard.IsJunkPathSafeToDelete(Path.Combine(windows, "explorer.exe")));
    }
}
