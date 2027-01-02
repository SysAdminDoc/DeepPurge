using DeepPurge.Core.Diagnostics;
using Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

public sealed class MappedDrivesTests
{
    [Fact]
    public void A_drive_mapped_in_the_users_session_but_not_visible_here_is_explained_with_its_unc_path()
    {
        var rootPath = $@"Software\DeepPurgeTests\network-{Guid.NewGuid():N}";
        try
        {
            using (var root = Registry.CurrentUser.CreateSubKey(rootPath))
            {
                using (var z = root.CreateSubKey("z")) z.SetValue("RemotePath", @"\\nas\media");
                using (var y = root.CreateSubKey("Y")) y.SetValue("RemotePath", @"\\nas\docs");
                using (root.CreateSubKey("NotALetter")) { }
            }

            IReadOnlyList<MappedDrive> hidden;
            using (var root = Registry.CurrentUser.OpenSubKey(rootPath))
                hidden = MappedDrives.Hidden(root, letter => letter == 'Y');

            var drive = Assert.Single(hidden);
            Assert.Equal('Z', drive.Letter);
            Assert.Contains(@"\\nas\media\Movies\old", MappedDrives.Explain(@"z:\Movies\old", hidden));
            Assert.Equal(string.Empty, MappedDrives.Explain(@"Y:\Docs", hidden));
            Assert.Equal(string.Empty, MappedDrives.Explain(@"C:\Users", hidden));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(rootPath, throwOnMissingSubKey: false);
        }
    }
}
