using System.Security.Cryptography;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Schedule;
using Xunit;

namespace DeepPurge.Tests;

public sealed class CompanionCliTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "DeepPurgeCompanionTests",
        Guid.NewGuid().ToString("N"));
    private readonly List<ExternalProcessCommand> _launched = new();

    public CompanionCliTests() => Directory.CreateDirectory(Path.Combine(_root, "app"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Swapped_cli_or_dll_never_launches_and_the_genuine_pair_runs_from_the_store()
    {
        var cli = Write("app/DeepPurgeCli.exe", "MZgenuine cli");
        var dll = Write("app/e_sqlite3.dll", "MZgenuine sqlite");
        var manifest = new CompanionManifest(Hash(cli), Natives(("e_sqlite3.dll", Hash(dll))));

        File.WriteAllText(cli, "MZswapped cli");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(manifest, cli));
        Assert.Contains("doesn't match", error.Message);

        File.WriteAllText(cli, "MZgenuine cli");
        File.WriteAllText(dll, "MZswapped sqlite");
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(manifest, cli));
        Assert.Contains("e_sqlite3.dll", error.Message);
        Assert.Empty(_launched);

        File.WriteAllText(dll, "MZgenuine sqlite");
        await Run(manifest, cli);
        var launched = Assert.Single(_launched);
        var bundle = Path.GetDirectoryName(launched.FileName)!;
        Assert.StartsWith(Path.Combine(_root, "store", "v2") + Path.DirectorySeparatorChar, launched.FileName);
        Assert.Equal(Path.GetFileName(cli), Path.GetFileName(launched.FileName));
        Assert.Equal("MZgenuine sqlite", File.ReadAllText(Path.Combine(bundle, "e_sqlite3.dll")));
    }

    [Fact]
    public async Task A_portable_install_runs_the_protected_copy_in_its_data_folder_with_the_portable_flag()
    {
        var cli = Write("app/DeepPurgeCli.exe", "MZgenuine cli");
        var manifest = new CompanionManifest(Hash(cli), Natives());
        var dataFolder = Directory.CreateDirectory(Path.Combine(_root, "app", "Data")).FullName;

        await Run(manifest, cli);
        await Run(manifest, cli, dataFolder);

        Assert.Equal(2, _launched.Count);
        Assert.DoesNotContain(ScheduleManager.PortableDataFlag, _launched[0].Arguments);
        Assert.Null(_launched[0].WorkingDirectory);
        Assert.Equal(new[] { "clean", "junk", "--dry-run", ScheduleManager.PortableDataFlag }, _launched[1].Arguments);
        Assert.Equal(dataFolder, _launched[1].WorkingDirectory);
    }

    [Fact]
    public void Native_guard_refuses_a_dll_that_does_not_match_its_hash()
    {
        var app = Path.Combine(_root, "app");
        var dll = Write("app/e_sqlite3.dll", "MZgenuine sqlite");
        var natives = Natives(("e_sqlite3.dll", Hash(dll)));
        Assert.True(NativeLibraryGuard.VerifyAndPreload(app, natives, load: false).Verified);

        File.WriteAllText(dll, "MZplanted sqlite");
        var check = NativeLibraryGuard.VerifyAndPreload(app, natives, load: false);
        Assert.False(check.Verified);
        Assert.True(check.ManifestPresent);
        Assert.Contains("e_sqlite3.dll", check.Message);
    }

    private Task<ExternalProcessResult> Run(CompanionManifest manifest, string cli, string? portableDataFolder = null)
        => new CompanionCli(
                new ScheduledExecutableStore(Path.Combine(_root, "store"), requireTrustedAcl: false, manifest),
                (command, _) =>
                {
                    _launched.Add(command);
                    return Task.FromResult<ExternalProcessResult>(null!);
                },
                () => portableDataFolder)
            .RunVerifiedAsync(cli, new[] { "clean", "junk", "--dry-run" }, TimeSpan.FromMinutes(1));

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Hash(string path)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static Dictionary<string, string> Natives(params (string Name, string Hash)[] entries)
        => entries.ToDictionary(e => e.Name, e => e.Hash, StringComparer.OrdinalIgnoreCase);
}
