using DeepPurge.Core.Drivers;
using Xunit;

namespace DeepPurge.Tests;

/// <summary>
/// Recorded-shape output of <c>pnputil /enum-drivers /devices /ids</c>
/// (Windows 11 26300), with made-up packages and devices.
/// </summary>
public sealed class DriverSafetyPolicyTests
{
    private const string DevicesXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <PnpUtil Version="10.0.26300" Command="/enum-drivers /devices /ids /format xml">
            <Driver DriverName="oem10.inf">
                <OriginalName>acmeaudio.inf</OriginalName>
                <ProviderName>Acme</ProviderName>
                <ClassName>MEDIA</ClassName>
                <DriverVersion>01/02/2026 1.0.0.0</DriverVersion>
                <DriverPackageId>acmeaudio.inf_amd64_aaaaaaaaaaaaaaaa</DriverPackageId>
                <Devices>
                    <Device InstanceId="HDAUDIO\FUNC_01&amp;VEN_1234\1">
                        <DeviceDescription>Acme Audio</DeviceDescription>
                        <Status>Started</Status>
                    </Device>
                </Devices>
            </Driver>
            <Driver DriverName="oem11.inf">
                <OriginalName>oldphone.inf</OriginalName>
                <ProviderName>Phone Co</ProviderName>
                <ClassName>USBDevice</ClassName>
                <DriverVersion>01/02/2020 2.0.0.0</DriverVersion>
                <DriverPackageId>oldphone.inf_amd64_bbbbbbbbbbbbbbbb</DriverPackageId>
                <Devices>
                    <Device InstanceId="USB\VID_0001&amp;PID_0002\X">
                        <DeviceDescription>Old Phone</DeviceDescription>
                        <Status>Disconnected</Status>
                    </Device>
                </Devices>
            </Driver>
            <Driver DriverName="oem12.inf">
                <OriginalName>bootfilter.inf</OriginalName>
                <ProviderName>Acme</ProviderName>
                <ClassName>DiskDrive</ClassName>
                <DriverVersion>01/02/2026 3.0.0.0</DriverVersion>
                <DriverPackageId>bootfilter.inf_amd64_cccccccccccccccc</DriverPackageId>
            </Driver>
            <Driver DriverName="oem13.inf">
                <OriginalName>spare.inf</OriginalName>
                <ProviderName>Acme</ProviderName>
                <ClassName>Printer</ClassName>
                <DriverVersion>01/02/2024 4.0.0.0</DriverVersion>
                <DriverPackageId>spare.inf_amd64_dddddddddddddddd</DriverPackageId>
            </Driver>
        </PnpUtil>
        """;

    private static readonly DriverServiceInfo[] BootServices =
    {
        new("BootFilter", 0, @"System32\DriverStore\FileRepository\bootfilter.inf_amd64_cccccccccccccccc\bootfilter.sys"),
    };

    [Fact]
    public async Task Packages_on_present_devices_or_boot_services_are_pinned_and_removal_skips_uninstall()
    {
        using var temp = new TempDir();
        var tool = new FakeTool(args => args[0] switch
        {
            "/enum-drivers" => DevicesXml,
            "/export-driver" => Export(args[2]),
            _ => "Driver package deleted successfully.",
        });
        var scanner = Scanner(temp.Path, tool, () => BootServices);

        var packages = (await scanner.EnumerateAsync(TestContext.Current.CancellationToken))
            .ToDictionary(p => p.PublishedName);

        Assert.False(packages["oem10.inf"].MutationSupported);
        Assert.Equal("In use by Acme Audio.", packages["oem10.inf"].SafetyReason);
        Assert.False(packages["oem12.inf"].MutationSupported);
        Assert.Contains("boot-start", packages["oem12.inf"].SafetyReason);
        Assert.True(packages["oem11.inf"].MutationSupported);
        Assert.Contains("disconnected", packages["oem11.inf"].SafetyReason);
        Assert.True(packages["oem13.inf"].MutationSupported);

        await scanner.DeleteAsync(packages["oem11.inf"], ct: TestContext.Current.CancellationToken);
        await scanner.DeleteAsync(packages["oem13.inf"], uninstallFromDevices: true, ct: TestContext.Current.CancellationToken);
        var deletes = tool.Calls.Where(c => c[0] == "/delete-driver").ToList();
        Assert.Equal(new[] { "/delete-driver", "oem11.inf" }, deletes[0]);
        Assert.Equal(new[] { "/delete-driver", "oem13.inf", "/uninstall" }, deletes[1]);
    }

    [Fact]
    public async Task Without_device_or_service_lists_nothing_is_removable()
    {
        const string plainList = """
            Microsoft PnP Utility

            Published Name:     oem13.inf
            Original Name:      spare.inf
            Provider Name:      Acme
            Class Name:         Printer
            Driver Version:     01/02/2024 4.0.0.0

            """;
        // Older pnputil prints its help for /devices and /ids.
        var tool = new FakeTool(args => args.Count == 1 ? plainList : "PNPUTIL [/add-driver <...> | /delete-driver <...> |");
        using var temp = new TempDir();

        var oldBuild = await Scanner(temp.Path, tool, () => BootServices).EnumerateAsync(TestContext.Current.CancellationToken);
        var noServices = await Scanner(temp.Path, new FakeTool(_ => DevicesXml), () => null)
            .EnumerateAsync(TestContext.Current.CancellationToken);

        Assert.All(oldBuild, p => Assert.False(p.MutationSupported));
        Assert.Contains("devices", Assert.Single(oldBuild).SafetyReason);
        Assert.All(noServices, p => Assert.False(p.MutationSupported));

        // The text form separates device blocks with blank lines inside one package.
        var text = DriverStoreScanner.ParseText("""
            Published Name:     oem11.inf
            Original Name:      oldphone.inf
            Driver Package ID:  oldphone.inf_amd64_bbbbbbbbbbbbbbbb
            Devices:
                Instance ID:        USB\VID_0001&PID_0002\X
                Device Description: Old Phone
                Status:             Disconnected

                Instance ID:        USB\VID_0001&PID_0002\Y
                Device Description: Old Phone
                Status:             Started

            Published Name:     oem13.inf
            Original Name:      spare.inf

            """);
        Assert.Equal(2, text.Count);
        Assert.Equal("oldphone.inf_amd64_bbbbbbbbbbbbbbbb", text[0].DriverPackageId);
        Assert.Equal(new[] { false, true }, text[0].Devices.Select(d => d.IsPresent));
        Assert.Empty(text[1].Devices);
    }

    private static string Export(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "pkg.inf"), "[Version]\nSignature=\"$Windows NT$\"\n");
        return "Driver package exported.";
    }

    private static DriverStoreScanner Scanner(
        string root,
        FakeTool tool,
        Func<IReadOnlyList<DriverServiceInfo>?> services)
        => new(
            tool,
            new DriverRollbackStore(root, new DriverOperationLedger(Path.Combine(root, "operations.jsonl")), requireTrustedAcl: false),
            services);

    private sealed class FakeTool(Func<IReadOnlyList<string>, string> output) : IDriverPackageTool
    {
        public List<IReadOnlyList<string>> Calls { get; } = new();

        public Task<DriverToolResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
        {
            Calls.Add(arguments.ToArray());
            return Task.FromResult(new DriverToolResult(Started: true, ExitCode: 0, Output: output(arguments)));
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "DeepPurge-DriverPolicyTests", Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch { /* best-effort test cleanup */ }
        }
    }
}
