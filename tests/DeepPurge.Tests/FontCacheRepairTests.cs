using DeepPurge.Core.Repair;
using Xunit;

namespace DeepPurge.Tests;

public sealed class FontCacheRepairTests : IDisposable
{
    private readonly string _cache = Path.Combine(
        Path.GetTempPath(),
        "DeepPurgeFontCacheTests",
        Guid.NewGuid().ToString("N"));

    public FontCacheRepairTests() => Directory.CreateDirectory(_cache);

    public void Dispose()
    {
        try { Directory.Delete(_cache, recursive: true); } catch { }
    }

    [Fact]
    public async Task A_service_that_will_not_stop_fails_the_repair_and_says_which()
    {
        File.WriteAllBytes(Path.Combine(_cache, "FontCache-System.dat"), new byte[16]);
        var log = new Lines();
        var host = Host(stop: name => name == "FontCache" ? "Access is denied." : null);

        var exit = await WindowsRepairEngine.RebuildFontCacheAsync(log, host, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Contains("[error] FontCache didn't stop: Access is denied.", log.All);
    }

    [Fact]
    public async Task Cache_files_that_all_stay_fail_the_repair_until_one_is_removed()
    {
        var cacheFile = Path.Combine(_cache, "FNTCACHE.DAT");
        File.WriteAllBytes(cacheFile, new byte[16]);
        File.WriteAllBytes(Path.Combine(_cache, "unrelated.dat"), new byte[16]);
        var log = new Lines();

        int exit;
        using (new FileStream(cacheFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            exit = await WindowsRepairEngine.RebuildFontCacheAsync(log, Host(), CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Contains(log.All, line => line.StartsWith("[error] The font cache file couldn't be removed", StringComparison.Ordinal));

        Assert.Equal(0, await WindowsRepairEngine.RebuildFontCacheAsync(new Lines(), Host(), CancellationToken.None));
        Assert.False(File.Exists(cacheFile));
        Assert.True(File.Exists(Path.Combine(_cache, "unrelated.dat")));
    }

    private WindowsRepairEngine.FontCacheHost Host(Func<string, string?>? stop = null)
        => new(
            (name, _) => Task.FromResult(stop?.Invoke(name)),
            (_, _) => Task.FromResult<string?>(null),
            new[] { _cache });

    private sealed class Lines : IProgress<string>
    {
        public List<string> All { get; } = new();
        public void Report(string value) => All.Add(value);
    }
}
