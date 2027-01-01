using DeepPurge.Core.Safety;
using DeepPurge.Core.FileSystem;
using Xunit;

namespace DeepPurge.Tests;

public class VolumeFileSystemTests
{
    [Fact]
    public void GetForPath_returns_filesystem_for_temp_volume()
    {
        var info = VolumeFileSystem.GetForPath(Path.GetTempPath());

        Assert.False(string.IsNullOrWhiteSpace(info.RootPath));
        Assert.False(string.IsNullOrWhiteSpace(info.FileSystemName));
        Assert.Equal(!info.IsNtfs, info.UsesFallbackEnumeration);
    }

    [Theory]
    [InlineData("a.msi", true)]
    [InlineData("a.msp", true)]
    [InlineData("a.txt", false)]
    [InlineData(@"$PatchCache$\a.msi", false)]
    public void WindowsInstallerPackage_helper_matches_msi_and_msp(string relative, bool expected)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer", relative);

        Assert.Equal(expected, SafetyGuard.IsWindowsInstallerPackagePath(path));
    }
}
