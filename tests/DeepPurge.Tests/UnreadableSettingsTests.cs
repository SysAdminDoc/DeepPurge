using DeepPurge.Core.App;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

[CollectionDefinition(nameof(UnreadableSettingsCollection), DisableParallelization = true)]
public sealed class UnreadableSettingsCollection;

// The unreadable state is process-wide, so these tests must not overlap with
// any test that asks SafetyGuard about a path.
[Collection(nameof(UnreadableSettingsCollection))]
public sealed class UnreadableSettingsTests
{
    [Fact]
    public void Corrupt_settings_file_is_kept_byte_for_byte_and_copied()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dp-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var corrupt = "{ \"schemaVersion\": 1, \"settings\": { \"excludedPaths\": [ \"C:\\\\Keep\" "u8.ToArray();
            File.WriteAllBytes(path, corrupt);
            var now = new DateTime(2026, 12, 31, 18, 5, 9);

            var settings = AppSettings.LoadFrom(path, now, out var reason, out var copy);

            Assert.NotNull(reason);
            Assert.Empty(settings.ExcludedPaths);
            Assert.Equal(Path.Combine(dir, "settings.json.unreadable-20261231-180509"), copy);
            Assert.Equal(corrupt, File.ReadAllBytes(copy!));
            Assert.Equal(corrupt, File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Unreadable_settings_refuse_deletion_and_never_save()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dp-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var target = Path.Combine(dir, "settings.json");
            var original = "not json at all"u8.ToArray();
            File.WriteAllBytes(target, original);
            var victim = Path.Combine(dir, "victim.txt");
            File.WriteAllText(victim, "data");
            Assert.True(SafetyGuard.IsPathSafeToDelete(victim));

            using (AppSettings.SimulateUnreadableForTests("settings.json failed validation"))
            {
                Assert.False(SafetyGuard.IsPathSafeToDelete(victim));
                Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(@"HKCU\Software\DeepPurgeTest"));
                Assert.False(new AppSettings().SaveTo(target));
            }

            Assert.Equal(original, File.ReadAllBytes(target));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
