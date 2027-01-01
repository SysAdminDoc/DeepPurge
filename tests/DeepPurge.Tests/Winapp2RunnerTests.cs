using DeepPurge.Core.App;
using DeepPurge.Core.Cleaning;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public sealed class Winapp2RunnerTests
{
    // Entries copied from MoscaDotTo/Winapp2 v261121 (Winapp2.ini, CC BY-SA 4.0,
    // https://github.com/MoscaDotTo/Winapp2), plus one entry with syntax the
    // runner doesn't support.
    private const string UpstreamFixture = """
        ; Version: 261121
        [Google Chrome Pinned Tabs *]
        LangSecRef=3029
        DetectFile=%LocalAppData%\Google\Chrome*
        RegKey1=HKCU\Software\Google\Chrome Beta\PreferenceMACs\Default|pinned_tabs
        RegKey4=HKCU\Software\Google\Chrome\PreferenceMACs\Default|pinned_tabs

        [Everything *]
        LangSecRef=3024
        DetectFile1=%AppData%\Everything
        FileKey1=%AppData%\Everything|*.csv;*.tmp;*.txt
        ExcludeKey1=FILE|%AppData%\Everything\|Filters.csv

        [Windows Logs *]
        LangSecRef=3025
        FileKey40=%WinDir%\System32\WDI\LogFiles\StartupInfo|*|RECURSE

        [Future Syntax]
        LangSecRef=3025
        FileKey1=%LocalLowAppData%\Vendor|*.log
        ExcludeKey1=GLOB|%LocalAppData%\Vendor\|*.keep
        """;

    [Fact]
    public async Task Exclusions_keep_files_and_subtrees_including_under_removeself()
    {
        var root = Path.Combine(Path.GetTempPath(), "dp-w2-" + Guid.NewGuid().ToString("N"));
        try
        {
            var junk = Path.Combine(root, "junk");
            var saves = Path.Combine(root, "saves", "slot1");
            Directory.CreateDirectory(junk);
            Directory.CreateDirectory(saves);
            File.WriteAllText(Path.Combine(root, "keep.txt"), "keep");
            File.WriteAllText(Path.Combine(root, "cache.txt"), "x");
            File.WriteAllText(Path.Combine(junk, "a.txt"), "x");
            File.WriteAllText(Path.Combine(saves, "game.txt"), "save");

            var entry = new Winapp2Entry { Section = "Fixture" };
            entry.FileKeys.Add($@"{root}|*.*|REMOVESELF");
            entry.ExcludeKeys.Add($@"FILE|{root}\|keep.txt");
            entry.ExcludeKeys.Add($@"PATH|{Path.Combine(root, "saves")}\");

            var summary = await new Winapp2Runner().RunAsync(
                new[] { entry }, new DeleteOptions(DryRun: true), ct: TestContext.Current.CancellationToken);

            var previewed = summary.Results.Where(r => r.IsPreview).Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains(Path.Combine(root, "cache.txt"), previewed);
            Assert.Contains(Path.Combine(junk, "a.txt"), previewed);
            Assert.Contains(junk, previewed);                       // emptied subfolder goes
            Assert.DoesNotContain(Path.Combine(root, "keep.txt"), previewed);
            Assert.DoesNotContain(Path.Combine(saves, "game.txt"), previewed);
            Assert.DoesNotContain(saves, previewed);
            Assert.DoesNotContain(root, previewed);                 // still holds kept files
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Upstream_syntax_validates_per_entry_and_expands_winapp2_variables()
    {
        var entries = Winapp2Parser.Parse(new StringReader(UpstreamFixture));

        Assert.True(Winapp2Updater.TryValidateDownloadedEntries(entries, out var reason, out var skipped), reason);
        var only = Assert.Single(skipped);
        Assert.StartsWith("Future Syntax:", only);
        Assert.Contains("GLOB", only);

        Assert.True(Winapp2RegKey.TryParse(entries[0].RegKeys[1], out var value, out _));
        Assert.Equal(@"HKCU\Software\Google\Chrome\PreferenceMACs\Default", value.KeyPath);
        Assert.Equal("pinned_tabs", value.ValueName);

        Assert.True(Winapp2Paths.TryExpand(@"%LocalLowAppData%\Vendor", out var lowPath, out _));
        Assert.Equal(Path.Combine(UserIdentity.RealProfilePath, "AppData", "LocalLow", "Vendor"), lowPath);
        Assert.True(Winapp2Paths.TryExpand(@"%Documents%\Vendor", out var docsPath, out _));
        Assert.StartsWith(UserIdentity.RealProfilePath.Split('\\')[0], docsPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"\Vendor", docsPath);
    }

    [Fact]
    public async Task Wildcard_folders_detect_and_clean_each_match_but_never_through_a_junction()
    {
        var root = Path.Combine(Path.GetTempPath(), "dp-w2-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(Path.GetTempPath(), "dp-w2-out-" + Guid.NewGuid().ToString("N"));
        var vendor = Path.Combine(root, "Vendor");
        var link = Path.Combine(vendor, "App3");
        try
        {
            foreach (var app in new[] { "App1", "App2" })
            {
                Directory.CreateDirectory(Path.Combine(vendor, app));
                File.WriteAllText(Path.Combine(vendor, app, "a.log"), "x");
                File.WriteAllText(Path.Combine(vendor, app, "a.keep.log"), "x");
            }
            Directory.CreateDirectory(Path.Combine(vendor, "Other"));
            File.WriteAllText(Path.Combine(vendor, "Other", "a.log"), "x");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "a.log"), "x");
            SafetyGuardDeletionTests.CreateJunction(link, outside);

            var detect = new Winapp2Entry { Section = "Detect" };
            detect.DetectFile.Add($@"{vendor}\App*");
            Assert.True(detect.IsApplicable());
            var absent = new Winapp2Entry { Section = "Absent" };
            absent.DetectFile.Add($@"{vendor}\Nope*");
            Assert.False(absent.IsApplicable());

            var entry = new Winapp2Entry { Section = "Fixture" };
            entry.FileKeys.Add($@"{vendor}\App*|*.log");
            entry.ExcludeKeys.Add($@"FILE|{Path.Combine(vendor, "App2")}\|a.keep.log");

            var summary = await new Winapp2Runner().RunAsync(
                new[] { entry }, new DeleteOptions(DryRun: true), ct: TestContext.Current.CancellationToken);

            var previewed = summary.Results.Where(r => r.IsPreview).Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains(Path.Combine(vendor, "App1", "a.log"), previewed);
            Assert.Contains(Path.Combine(vendor, "App1", "a.keep.log"), previewed);
            Assert.Contains(Path.Combine(vendor, "App2", "a.log"), previewed);
            Assert.DoesNotContain(Path.Combine(vendor, "App2", "a.keep.log"), previewed);
            Assert.DoesNotContain(Path.Combine(vendor, "Other", "a.log"), previewed);
            Assert.DoesNotContain(previewed, p => p.StartsWith(link, StringComparison.OrdinalIgnoreCase) ||
                                                  p.StartsWith(outside, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            SafetyGuardDeletionTests.RemoveJunction(link);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task Windows_logs_rule_never_touches_StartupInfo()
    {
        var entries = Winapp2Parser.Parse(new StringReader(UpstreamFixture));
        var logs = entries.Single(e => e.Section == "Windows Logs *");

        var summary = await new Winapp2Runner().RunAsync(
            new[] { logs }, new DeleteOptions(DryRun: true), ct: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(summary.Results, r => r.IsPreview || r.IsConfirmed);
    }
}
