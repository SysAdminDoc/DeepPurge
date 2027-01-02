using DeepPurge.Core.Models;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public sealed class LocalUninstallerFinderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"DeepPurge_Uninstallers_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Unregistered_inno_and_nsis_uninstallers_are_found_and_pass_the_shared_folder_guard()
    {
        var game = Path.Combine(_root, "Game");
        var tools = Path.Combine(game, "Tools");
        Directory.CreateDirectory(tools);
        File.WriteAllBytes(Path.Combine(game, "unins000.exe"), new byte[] { 0x4D, 0x5A });
        File.WriteAllBytes(Path.Combine(game, "unins000.dat"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(game, "unins001.exe"), new byte[] { 0x4D, 0x5A }); // no .dat: not Inno's
        File.WriteAllBytes(Path.Combine(tools, "uninst.exe"), new byte[] { 0x4D, 0x5A });
        File.WriteAllBytes(Path.Combine(tools, "uninstall.exe"), new byte[] { 0x4D, 0x5A }); // no NSIS marker

        var found = LocalUninstallerFinder.Find(game);
        Assert.Equal(new[] { "Inno Setup", "NSIS" }, found.Select(f => f.Kind));
        Assert.EndsWith("unins000.exe", found[0].ExePath);
        Assert.EndsWith(@"Tools\uninst.exe", found[1].ExePath);

        var program = LocalUninstallerFinder.AsProgram(found[0]);
        Assert.Equal(game, program.InstallLocation);
        Assert.Equal(string.Empty, UninstallLaunchPolicy.InstallFolderRefusal(program, Array.Empty<InstalledProgram>()));

        // An uninstaller in a folder that holds another installed program is refused.
        var editor = new InstalledProgram { DisplayName = "Editor", InstallLocation = tools };
        Assert.Contains("Editor", UninstallLaunchPolicy.InstallFolderRefusal(program, new[] { editor }));
    }
}
