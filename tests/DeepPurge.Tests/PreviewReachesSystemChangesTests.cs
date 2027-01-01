using DeepPurge.Core.Models;
using DeepPurge.Core.Shortcuts;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public class PreviewReachesSystemChangesTests
{
    [Fact]
    public async Task Batch_uninstall_in_preview_leaves_the_program_in_place()
    {
        var root = Path.Combine(Path.GetTempPath(), $"DeepPurge_PreviewBatch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "app.exe"), "not a real program");
        try
        {
            var portable = new InstalledProgram
            {
                DisplayName = "Preview Portable",
                InstallLocation = root,
                PackageManager = "portable",
                Source = RegistrySource.Portable,
            };

            var results = await new UninstallEngine().UninstallBatchAsync(
                new[] { portable },
                ScanMode.Moderate,
                createRestorePoint: false,
                dryRun: true,
                ct: TestContext.Current.CancellationToken);

            Assert.True(results.Single().IsPreview, results.Single().ErrorOutput);
            Assert.True(File.Exists(Path.Combine(root, "app.exe")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Broken_shortcut_recycle_in_preview_counts_without_moving()
    {
        var path = Path.Combine(Path.GetTempPath(), $"DeepPurge_PreviewLink_{Guid.NewGuid():N}.lnk");
        File.WriteAllText(path, "stand-in shortcut");
        try
        {
            var broken = new ShortcutEntry
            {
                Path = path,
                SizeBytes = new FileInfo(path).Length,
                Status = ShortcutStatus.Broken,
            };

            var count = new ShortcutRepairScanner().RecycleBroken(new[] { broken }, dryRun: true);

            Assert.Equal(1, count);
            Assert.True(File.Exists(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
