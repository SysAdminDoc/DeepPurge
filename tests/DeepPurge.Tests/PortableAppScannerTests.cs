using DeepPurge.Core.Models;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public sealed class PortableAppScannerTests
{
    [Fact]
    public void Exe_at_the_top_of_a_scan_root_owns_only_its_own_files()
    {
        var downloads = Path.Combine(Path.GetTempPath(), "dp-portable-" + Guid.NewGuid().ToString("N"), "Downloads");
        try
        {
            Directory.CreateDirectory(downloads);
            var looseExe = Path.Combine(downloads, "tool.exe");
            WriteExe(looseExe);
            File.WriteAllText(Path.Combine(downloads, "tool.ini"), "[x]");
            File.WriteAllText(Path.Combine(downloads, "tool.exe.config"), "<configuration />");
            File.WriteAllText(Path.Combine(downloads, "tax-return.pdf"), "keep");
            // Named like the tool but not its settings or logs: these stay.
            File.WriteAllText(Path.Combine(downloads, "tool.pdf"), "keep");
            File.WriteAllText(Path.Combine(downloads, "tool.old.exe"), "keep");
            File.WriteAllText(Path.Combine(downloads, "tool"), "keep");

            var appFolder = Path.Combine(downloads, "Viewer");
            Directory.CreateDirectory(appFolder);
            WriteExe(Path.Combine(appFolder, "viewer.exe"));

            var apps = PortableAppScanner.Scan(new[] { downloads });
            var programs = new List<InstalledProgram>();
            PortableAppScanner.InjectIntoPrograms(programs, apps);

            var loose = Assert.Single(programs, p => p.DisplayName == "tool");
            Assert.True(loose.PortableExeOnly);
            Assert.Equal("", loose.InstallLocation);
            Assert.Equal(looseExe, loose.PortableExePath);
            var owned = UninstallEngine.GetPortableExecutableFiles(looseExe)
                .Select(Path.GetFileName)
                .OrderBy(n => n)
                .ToList();
            Assert.Equal(new[] { "tool.exe", "tool.exe.config", "tool.ini" }, owned);

            var inFolder = Assert.Single(programs, p => p.DisplayName == "viewer");
            Assert.False(inFolder.PortableExeOnly);
            Assert.Equal(appFolder, inFolder.InstallLocation);
        }
        finally
        {
            var root = Path.GetDirectoryName(downloads)!;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Known_folders_and_drive_roots_are_never_deletion_targets()
    {
        Assert.False(SafetyGuard.IsPathSafeToDelete(KnownFolders.RealDownloads));
        Assert.False(SafetyGuard.IsPathSafeToDelete(KnownFolders.RealDesktop));
        Assert.False(SafetyGuard.IsPathSafeToDelete(KnownFolders.ResolveRealShellFolder("Personal", "Documents")));
        Assert.False(SafetyGuard.IsPathSafeToDelete(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        Assert.False(SafetyGuard.IsPathSafeToDelete(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)));
        Assert.False(SafetyGuard.IsPathSafeToDelete(Path.GetPathRoot(Path.GetTempPath())!));
    }

    private static void WriteExe(string path)
    {
        var bytes = new byte[600 * 1024];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        File.WriteAllBytes(path, bytes);
    }
}
