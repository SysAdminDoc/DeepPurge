using DeepPurge.Core.Execution;
using DeepPurge.Core.Models;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public sealed class WingetProductCodeRouteTests
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";

    [Fact]
    public void Only_entries_winget_registered_get_the_product_code_route()
    {
        const string actionlintCode = "rhysd.actionlint_Microsoft.Winget.Source_8wekyb3d8bbwe";
        var actionlint = Entry(actionlintCode, @"HKCU\" + Uninstall + actionlintCode,
            $"winget uninstall --product-code {actionlintCode}", "rhysd.actionlint");
        var msi = Entry("{11111111-2222-3333-4444-555555555555}", @"HKLM\" + Uninstall + "{11111111-2222-3333-4444-555555555555}",
            "MsiExec.exe /X{11111111-2222-3333-4444-555555555555}", "");
        var exe = Entry("Foo", @"HKLM\" + Uninstall + "Foo", "\"C:\\Program Files\\Foo\\unins000.exe\"", "");
        var otherKeysCommand = Entry("Bar", @"HKCU\" + Uninstall + "Bar", "winget uninstall --product-code Other", "");
        const string aliceCode = "alice.tool_Microsoft.Winget.Source_8wekyb3d8bbwe";
        var alices = Entry(aliceCode, @"HKU\S-1-5-21-1-2-3-1002\" + Uninstall + aliceCode,
            $"winget uninstall --product-code {aliceCode}", "alice.tool");
        alices.OwnerSid = "S-1-5-21-1-2-3-1002";

        foreach (var program in new[] { actionlint, msi, exe, otherKeysCommand, alices })
        {
            program.WinGetProductCode = InstalledProgramScanner.WinGetProductCodeFor(program);
            RemovalCapabilityInspector.Populate(program);
        }

        Assert.Equal(RemovalCapability.PackageManager, actionlint.RemovalCapability);
        Assert.Equal($"winget-product-code:{actionlintCode}", actionlint.RemovalSourceIdentity);
        Assert.Contains($"--product-code {actionlintCode} --exact --scope user", actionlint.UninstallerArguments);
        foreach (var native in new[] { msi, exe, otherKeysCommand })
        {
            Assert.Equal(string.Empty, native.WinGetProductCode);
            Assert.NotEqual(RemovalCapability.PackageManager, native.RemovalCapability);
        }
        Assert.Equal(RemovalCapability.PackageManager, alices.RemovalCapability);
        Assert.False(alices.UninstallerTrust.IsActionAvailable);
        Assert.Equal(UninstallLaunchPolicy.OtherAccountReason, alices.UninstallerTrust.Reason);

        var machine = PackageManagerCommandBuilder.CreateWingetProductCodeUninstallCommand(actionlintCode, machineScope: true);
        Assert.Contains("machine", machine.Arguments);
        Assert.Equal(ExternalProcessExecutionContext.CurrentProcess, machine.ExecutionContext);
    }

    private static InstalledProgram Entry(string keyName, string registryPath, string uninstallString, string wingetId)
        => new()
        {
            RegistryKeyName = keyName,
            RegistryPath = registryPath,
            DisplayName = keyName,
            UninstallString = uninstallString,
            WinGetPackageIdentifier = wingetId,
            Source = registryPath.StartsWith("HKLM", StringComparison.Ordinal)
                ? RegistrySource.HKLM_Uninstall
                : RegistrySource.HKCU_Uninstall,
        };
}
