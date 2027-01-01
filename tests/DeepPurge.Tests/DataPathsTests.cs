using DeepPurge.Core.App;
using Xunit;

namespace DeepPurge.Tests;

public class DataPathsTests
{
    [Fact]
    public void Root_is_non_empty_and_exists()
    {
        Assert.False(string.IsNullOrWhiteSpace(DataPaths.Root));
        Assert.True(Directory.Exists(DataPaths.Root));
    }

    [Fact]
    public void Subdirectories_are_auto_created()
    {
        // Simple behavioural check — exercising the property should ensure
        // the directory exists on disk.
        _ = DataPaths.Logs;
        _ = DataPaths.Backups;
        _ = DataPaths.Snapshots;
        _ = DataPaths.Cleaners;
        _ = DataPaths.Config;

        Assert.True(Directory.Exists(DataPaths.Logs));
        Assert.True(Directory.Exists(DataPaths.Backups));
        Assert.True(Directory.Exists(DataPaths.Snapshots));
        Assert.True(Directory.Exists(DataPaths.Cleaners));
        Assert.True(Directory.Exists(DataPaths.Config));
    }

    [Fact]
    public void A_junction_planted_in_the_data_folder_is_refused()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "datapaths-tests", Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "elsewhere");
        var backups = Path.Combine(root, "Backups");
        Directory.CreateDirectory(target);
        try
        {
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                       "cmd.exe", $"/d /c mklink /J \"{backups}\" \"{target}\"")
                   { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            {
                mklink.WaitForExit();
                Assert.Equal(0, mklink.ExitCode);
            }

            var file = Path.Combine(backups, "Cookies.bak");
            Assert.Throws<UnauthorizedAccessException>(() => DataPaths.ThrowIfLinked(file, root));
            Assert.Throws<UnauthorizedAccessException>(() => DataPaths.ThrowIfLinked(backups, root));
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));

            // A plain folder beside it is fine.
            var logs = Path.Combine(root, "Logs");
            Directory.CreateDirectory(logs);
            DataPaths.ThrowIfLinked(Path.Combine(logs, "activity.jsonl"), root);
        }
        finally
        {
            if (Directory.Exists(backups)) Directory.Delete(backups);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Settings_and_theme_files_are_paths_under_Config()
    {
        Assert.StartsWith(DataPaths.Config, DataPaths.ThemeFile);
        Assert.StartsWith(DataPaths.Config, DataPaths.SettingsFile);
    }
}
