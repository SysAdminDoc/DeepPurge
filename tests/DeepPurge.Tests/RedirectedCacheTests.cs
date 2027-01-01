using DeepPurge.Core.App;
using DeepPurge.Core.Data;
using DeepPurge.Core.FileSystem;
using Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

/// <summary>
/// Dev Drive guidance moves package caches with environment variables. The
/// desktop user's own Environment key says where they went.
/// </summary>
public sealed class RedirectedCacheTests
{
    private const string FakeSid = "S-1-5-21-1000000001-1000000002-1000000003-1002";

    [Fact]
    public void A_cache_variable_replaces_the_default_folder_in_junk_and_leftovers()
    {
        var id = Guid.NewGuid().ToString("N");
        var root = Path.Combine(AppContext.BaseDirectory, "redirected-cache-tests", id);
        var profile = Path.Combine(root, "Profile");
        var devDrive = Path.Combine(root, "DevDrive");
        var hivePath = $@"Software\DeepPurge-Tests\{id}";
        using var hive = Registry.CurrentUser.CreateSubKey(hivePath, writable: true);
        try
        {
            var defaultPip = Path.Combine(profile, "AppData", "Local", "pip", "cache");
            var defaultCargo = Path.Combine(profile, ".cargo");
            Directory.CreateDirectory(defaultPip);
            Directory.CreateDirectory(defaultCargo);

            var redirected = new Dictionary<string, string>
            {
                ["npm_config_cache"] = Path.Combine(devDrive, "npm"),
                ["PIP_CACHE_DIR"] = Path.Combine(devDrive, "pip"),
                ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(devDrive, "nuget-http"),
                ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(devDrive, "nuget-plugins"),
                ["RUSTUP_HOME"] = Path.Combine(devDrive, "rustup"),
            };
            using (var env = hive.CreateSubKey("Environment"))
            {
                foreach (var (name, folder) in redirected)
                {
                    Directory.CreateDirectory(folder);
                    env.SetValue(name, folder, RegistryValueKind.ExpandString);
                }
                // A drive root can't be told apart from what else is on it.
                env.SetValue("CARGO_HOME", Path.GetPathRoot(root)!, RegistryValueKind.String);
            }

            using var scope = UserContext.Use(new UserContext(FakeSid, profile, () => hive, isProcessUser: false));

            var junk = JunkFilesCleaner.ScanAppCaches().Files
                .Concat(JunkFilesCleaner.ScanNuGetCache().Files)
                .Select(file => file.Path)
                .ToList();
            foreach (var name in new[] { "npm_config_cache", "PIP_CACHE_DIR", "NUGET_HTTP_CACHE_PATH", "NUGET_PLUGINS_CACHE_PATH" })
                Assert.Contains(redirected[name], junk);
            Assert.DoesNotContain(defaultPip, junk);

            var node = Assert.IsType<LeftoverMatch>(LeftoverSignatureDb.FindMatch("Node.js"));
            Assert.Equal(new[] { redirected["npm_config_cache"] }, node.FilePaths.Where(p => p.StartsWith(root, StringComparison.OrdinalIgnoreCase)));
            var rust = Assert.IsType<LeftoverMatch>(LeftoverSignatureDb.FindMatch("Rust"));
            Assert.Contains(redirected["RUSTUP_HOME"], rust.FilePaths);
            Assert.DoesNotContain(defaultCargo, rust.FilePaths);
            Assert.DoesNotContain(Path.GetPathRoot(root)!, rust.FilePaths);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(hivePath, throwOnMissingSubKey: false);
            try { Directory.Delete(root, recursive: true); }
            catch { /* best-effort test cleanup */ }
        }
    }
}
