using System.Reflection;
using DeepPurge.Core.Models;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public class PackageManagerScannerTests
{
    [Fact]
    public void ParseChocolateyLimitOutput_reads_name_version_pairs()
    {
        var parse = typeof(PackageManagerScanner).GetMethod(
            "ParseChocolateyLimitOutput",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var entries = (List<ChocolateyEntry>)parse.Invoke(null, new object[]
        {
            "Chocolatey v2.4.3\r\ngit|2.45.1\r\n7zip|24.08\r\nmalformed\r\n"
        })!;

        Assert.Equal(2, entries.Count);
        Assert.Equal("git", entries[0].Name);
        Assert.Equal("2.45.1", entries[0].Version);
        Assert.Equal("7zip", entries[1].Name);
    }

    [Fact]
    public void Chocolatey_2_lists_without_local_only_and_1_keeps_it()
    {
        Assert.Equal(new[] { "list", "--limit-output", "--no-color" },
            PackageManagerScanner.ChocolateyListArguments("2.8.0\r\n"));
        Assert.Equal(new[] { "list", "--local-only", "--limit-output", "--no-color" },
            PackageManagerScanner.ChocolateyListArguments("1.4.0"));
        Assert.Contains("--local-only", PackageManagerScanner.ChocolateyListArguments(""));
    }

    [Fact]
    public void Package_source_parsers_tolerate_bad_output()
    {
        Assert.Empty(PackageManagerScanner.ParseWingetTable("not a winget table"));
        Assert.False(PackageManagerScanner.TryParseWingetTable("not a winget table", out _));
    }

    // Shaped like `winget list --output-locale en-US` redirected to a file
    // (v1.30.320): fixed-width columns, a dash rule, CRLF line ends.
    private const string RecordedWingetList =
        "Name                Id                       Version     Available   Source\r\n" +
        "---------------------------------------------------------------------------\r\n" +
        "7-Zip 26.07 (x64)   7zip.7zip                26.07                   winget\r\n" +
        "Contoso Widget      Contoso.Widget           2.4.0       2.5.1       winget\r\n" +
        "Local Tool          ARP\\Machine\\X64\\LocalT…  1.0\r\n";

    [Fact]
    public void Recorded_en_US_winget_list_parses_and_failures_say_winget_is_unavailable()
    {
        var entries = PackageManagerScanner.InterpretWingetList(
            new PackageManagerScanner.ProcessProbeResult(true, 0, RecordedWingetList, "", false));
        Assert.Equal(new[] { "7zip.7zip", "Contoso.Widget", "ARP\\Machine\\X64\\LocalT…" }, entries.Select(e => e.Id));
        Assert.Equal("2.5.1", entries[1].Available);
        Assert.Equal("winget", entries[1].Source);

        var localized = "Name                ID                       Version     Verfügbar   Quelle\r\n" +
                        "---------------------------------------------------------------------------\r\n" +
                        "7-Zip 26.07 (x64)   7zip.7zip                26.07                   winget\r\n";
        var notParseable = Assert.Throws<InvalidOperationException>(() => PackageManagerScanner.InterpretWingetList(
            new PackageManagerScanner.ProcessProbeResult(true, 0, localized, "", false)));
        Assert.Contains("not parseable", notParseable.Message);

        var busy = Assert.Throws<InvalidOperationException>(() => PackageManagerScanner.InterpretWingetList(
            new PackageManagerScanner.ProcessProbeResult(true, unchecked((int)0x8A150001), "", "", false)));
        Assert.Contains("0x8A150001", busy.Message);
        Assert.Throws<InvalidOperationException>(() => PackageManagerScanner.InterpretWingetList(
            new PackageManagerScanner.ProcessProbeResult(true, 0, "  \r\n", "", false)));
        Assert.Throws<InvalidOperationException>(() => PackageManagerScanner.InterpretWingetList(
            new PackageManagerScanner.ProcessProbeResult(true, 0, RecordedWingetList + "[stdout truncated]\r\n", "", false)));
    }

    [Theory]
    [InlineData("v1.30.320", true)]
    [InlineData("v1.31.12-preview", true)]
    [InlineData("v1.29.380", false)]
    [InlineData("garbage", false)]
    public void Only_winget_1_30_320_and_later_get_the_output_locale(string versionOutput, bool expectLocale)
    {
        var args = PackageManagerScanner.WingetListArguments(PackageManagerScanner.ParseWingetVersion(versionOutput));
        Assert.Equal(expectLocale, args.Contains("--output-locale"));
        Assert.DoesNotContain("json", args);
    }

    [Fact]
    public void Scoop_health_reports_missing_root_as_warning()
    {
        var missingRoot = Path.Combine(Path.GetTempPath(), "DeepPurgeMissingScoop", Guid.NewGuid().ToString("N"));

        var health = PackageManagerScanner.InspectScoopRoot(missingRoot);

        Assert.Equal("scoop", health.Source);
        Assert.Equal(DeepPurge.Core.Diagnostics.SelfTestStatus.Warn, health.Status);
        Assert.Contains("root", health.LastScannerStatus);
    }

    [Fact]
    public void Scoop_health_counts_app_directories_without_scoop_cli()
    {
        var root = Path.Combine(Path.GetTempPath(), "DeepPurgeScoopHealth", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "git"));
            Directory.CreateDirectory(Path.Combine(root, "scoop"));

            var health = PackageManagerScanner.InspectScoopRoot(root, version: "v0.5.0");

            Assert.Equal(DeepPurge.Core.Diagnostics.SelfTestStatus.Ok, health.Status);
            Assert.Equal(1, health.PackageCount);
            Assert.Equal(root, health.Root);
            Assert.Equal("v0.5.0", health.Version);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OemBloatScoring_flags_support_utilities_but_not_drivers()
    {
        var score = typeof(InstalledProgramScanner).GetMethod(
            "ScoreOemBloat",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var programs = new List<InstalledProgram>
        {
            new() { DisplayName = "Dell SupportAssist", Publisher = "Dell Inc." },
            new() { DisplayName = "Dell Touchpad Driver", Publisher = "Dell Inc." },
        };

        score.Invoke(null, new object[] { programs });

        Assert.True(programs[0].IsOemBloatCandidate);
        Assert.Contains("OEM", programs[0].FlagsDisplay);
        Assert.False(programs[1].IsOemBloatCandidate);
        Assert.Equal("", programs[1].OemBloatReason);
    }

    [Theory]
    [InlineData("Microsoft.PowerToys")]
    [InlineData("VideoLAN.VLC")]
    [InlineData("Git.Git")]
    [InlineData("7zip.7zip")]
    [InlineData("Some-Publisher.App_2")]
    public void Winget_upgrade_builder_accepts_normal_ids(string packageId)
    {
        var command = PackageManagerCommandBuilder.CreateWingetUpgradeCommand(packageId);
        var psi = command.ToStartInfo();

        Assert.Equal(
            PackageManagerExecutableResolver.Resolve("winget").ExecutablePath,
            psi.FileName);
        Assert.True(Path.IsPathFullyQualified(psi.FileName));
        Assert.False(psi.UseShellExecute);
        Assert.Equal(
            DeepPurge.Core.Execution.ExternalProcessExecutionContext.OriginalInteractiveUser,
            command.ExecutionContext);
        Assert.Equal(Environment.SystemDirectory, command.WorkingDirectory);
        Assert.Equal(new[]
        {
            "upgrade",
            "--id",
            packageId,
            "--exact",
            "--accept-source-agreements",
            "--accept-package-agreements",
        }, psi.ArgumentList);
        Assert.Equal("", psi.Arguments);
    }

    [Fact]
    public void Native_uninstall_builder_uses_winget_id_exact()
    {
        var command = PackageManagerCommandBuilder.CreateNativeUninstallCommand(
            "winget",
            "Microsoft.PowerToys",
            silent: true);
        var psi = command.ToStartInfo();

        Assert.Equal(
            PackageManagerExecutableResolver.Resolve("winget").ExecutablePath,
            psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.True(Path.IsPathFullyQualified(psi.FileName));
        Assert.Equal(
            DeepPurge.Core.Execution.ExternalProcessExecutionContext.OriginalInteractiveUser,
            command.ExecutionContext);
        Assert.Equal(new[]
        {
            "uninstall",
            "--id",
            "Microsoft.PowerToys",
            "--exact",
            "--disable-interactivity",
            "--accept-source-agreements",
            "--silent",
        }, psi.ArgumentList);
        Assert.Equal("", psi.Arguments);
    }

    [Fact]
    public void Native_uninstall_builder_uses_absolute_scoop_script()
    {
        var command = PackageManagerCommandBuilder.CreateNativeUninstallCommand(
            "scoop",
            "git",
            silent: false);
        var psi = command.ToStartInfo();
        var location = PackageManagerExecutableResolver.Resolve("scoop");

        Assert.Equal(
            DeepPurge.Core.Execution.WindowsExecutableResolver.ResolveSystemHelper("powershell.exe"),
            psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.True(Path.IsPathFullyQualified(location.ExecutablePath));
        Assert.Equal(
            new[]
            {
                "-NoLogo",
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy",
                "Bypass",
                "-File",
                location.ExecutablePath,
                "uninstall",
                "git",
            },
            psi.ArgumentList);
        Assert.Equal("", psi.Arguments);
        Assert.Equal(
            DeepPurge.Core.Execution.ExternalProcessExecutionContext.OriginalInteractiveUser,
            command.ExecutionContext);
    }

    [Fact]
    public void Native_uninstall_builder_uses_chocolatey_noninteractive_flags()
    {
        var command = PackageManagerCommandBuilder.CreateNativeUninstallCommand(
            "chocolatey",
            "7zip",
            silent: false);
        var psi = command.ToStartInfo();

        Assert.Equal(
            PackageManagerExecutableResolver.Resolve("chocolatey").ExecutablePath,
            psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(new[]
        {
            "uninstall",
            "7zip",
            "--yes",
            "--no-progress",
            "--no-color",
            "--limit-output",
        }, psi.ArgumentList);
        Assert.Equal("", psi.Arguments);
        Assert.Equal(
            DeepPurge.Core.Execution.ExternalProcessExecutionContext.OriginalInteractiveUser,
            command.ExecutionContext);
    }

    [Fact]
    public async Task Resolved_winget_runs_in_original_user_context_when_installed()
    {
        var location = PackageManagerExecutableResolver.Resolve("winget");
        if (!location.Exists) return;

        var command = PackageManagerExecutableResolver.CreateCommand(
            "winget",
            new[] { "--version" },
            TimeSpan.FromSeconds(10));
        var result = await DeepPurge.Core.Execution.ExternalProcessRunner.RunAsync(
            command,
            ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.StartError ?? result.CombinedOutput);
        Assert.Equal(location.ExecutablePath, result.Command.FileName);
        Assert.StartsWith("v", result.Output.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Native_uninstall_command_description_quotes_only_when_needed()
    {
        var command = PackageManagerCommandBuilder.DescribeNativeUninstallCommand(
            "winget",
            "Microsoft.PowerToys",
            silent: false);

        Assert.Equal(
            "winget uninstall --id Microsoft.PowerToys --exact --disable-interactivity --accept-source-agreements",
            command);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" Microsoft.PowerToys")]
    [InlineData("Microsoft.PowerToys ")]
    [InlineData("Publisher App")]
    [InlineData("Publisher.App&calc")]
    [InlineData("Publisher.App|calc")]
    [InlineData("Publisher.App\"")]
    [InlineData("Publisher.App%PATH%")]
    [InlineData("Publisher.App\r\ncalc")]
    [InlineData("-starts-with-dash")]
    public void Winget_upgrade_builder_rejects_shell_metacharacters(string packageId)
    {
        Assert.False(PackageManagerCommandBuilder.IsSafeWingetPackageId(packageId));
        Assert.Throws<ArgumentException>(() =>
            PackageManagerCommandBuilder.CreateWingetUpgradeCommand(packageId));
        Assert.Throws<ArgumentException>(() =>
            PackageManagerCommandBuilder.CreateNativeUninstallCommand("winget", packageId));
        Assert.Throws<ArgumentException>(() =>
            PackageManagerCommandBuilder.CreateNativeUninstallCommand("scoop", packageId));
        Assert.Throws<ArgumentException>(() =>
            PackageManagerCommandBuilder.CreateNativeUninstallCommand("chocolatey", packageId));
    }

    [Fact]
    public void Native_uninstall_builder_rejects_unknown_source()
    {
        Assert.False(PackageManagerCommandBuilder.IsSupportedNativeUninstallManager("steam"));
        Assert.Throws<NotSupportedException>(() =>
            PackageManagerCommandBuilder.CreateNativeUninstallCommand("steam", "12345"));
    }

    [Fact]
    public async Task UninstallEngine_dry_run_previews_package_only_native_uninstall()
    {
        var program = new InstalledProgram
        {
            DisplayName = "git",
            PackageManager = "scoop",
            PackageId = "git",
            UninstallString = "",
        };

        var result = await new UninstallEngine().UninstallAsync(
            program,
            ScanMode.Moderate,
            createRestorePoint: false,
            dryRun: true,
            ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.True(result.UninstallerSkipped);
        Assert.Contains("scoop uninstall git", result.Output);
    }

    [Fact]
    public void A_name_two_programs_share_gets_no_package_id()
    {
        var spaced = new InstalledProgram { DisplayName = "Foo Bar", DisplayVersion = "1.0" };
        var dashed = new InstalledProgram { DisplayName = "Foo-Bar", DisplayVersion = "1.0" };
        var lookup = PackageManagerScanner.BuildNameLookup(new[] { spaced, dashed });

        var match = PackageManagerScanner.MatchByName(lookup, "winget", "Foo Bar", "Contoso.FooBar", "1.0", null);

        Assert.Equal(PackageManagerScanner.NameMatch.Ambiguous, match);
        Assert.All(new[] { spaced, dashed }, program =>
        {
            Assert.Equal("", program.PackageId);
            Assert.Equal("", program.PackageManager);
            Assert.Contains("2 installed programs share that name", program.PackageMatchNote);
        });
    }

    [Fact]
    public void A_unique_name_needs_an_agreeing_version_and_the_id_only_lasts_one_scan()
    {
        var same = new InstalledProgram { DisplayName = "Widget Studio", DisplayVersion = "v2.4.0" };
        var other = new InstalledProgram { DisplayName = "Gadget Studio", DisplayVersion = "3.1" };
        var lookup = PackageManagerScanner.BuildNameLookup(new[] { same, other });

        Assert.Equal(PackageManagerScanner.NameMatch.Matched,
            PackageManagerScanner.MatchByName(lookup, "winget", "Widget Studio", "Contoso.Widget", "2.4", "2.5"));
        Assert.Equal(PackageManagerScanner.NameMatch.Unverified,
            PackageManagerScanner.MatchByName(lookup, "chocolatey", "Gadget Studio", "gadget-studio", "2.0", null));

        Assert.Equal("Contoso.Widget", same.PackageId);
        Assert.Equal("2.5", same.UpgradeAvailable);
        Assert.Equal("", other.PackageId);
        Assert.Contains("reports version 3.1", other.PackageMatchNote);

        PackageManagerScanner.ClearNameMatches(new[] { same, other });
        Assert.Equal("", same.PackageId);
        Assert.Equal("", same.PackageManager);
        Assert.Equal("", other.PackageMatchNote);
    }
}
