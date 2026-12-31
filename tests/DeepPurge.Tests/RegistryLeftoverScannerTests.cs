using DeepPurge.Core.Models;
using DeepPurge.Core.Registry;
using Xunit;

namespace DeepPurge.Tests;

public sealed class RegistryLeftoverScannerTests
{
    private static InstalledProgram Thunderbird() => new()
    {
        DisplayName = "Mozilla Thunderbird (x64 en-US)",
        Publisher = "Mozilla",
        RegistryKeyName = "Mozilla Thunderbird 128.0 (x64 en-US)",
        RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Mozilla Thunderbird 128.0 (x64 en-US)",
        InstallLocation = @"C:\Program Files\Mozilla Thunderbird",
        UninstallString = @"""C:\Program Files\Mozilla Thunderbird\uninstall\helper.exe""",
    };

    private static InstalledProgram Firefox() => new()
    {
        DisplayName = "Mozilla Firefox (x64 en-US)",
        Publisher = "Mozilla",
        RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Mozilla Firefox 133.0 (x64 en-US)",
    };

    [Fact]
    public void Publisher_key_is_never_safe_and_names_the_other_installed_product()
    {
        var target = Thunderbird();
        var (terms, publisher) = RegistryLeftoverScanner.BuildSearchTermsFor(target);
        Assert.Equal("Mozilla", publisher);
        var exclusions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        const string publisherKey = @"HKLM\SOFTWARE\Mozilla";
        Assert.Equal(LeftoverConfidence.Moderate,
            RegistryLeftoverScanner.ClassifyRegistryConfidence(publisherKey, terms, publisher, exclusions));
        Assert.Equal(LeftoverConfidence.Safe,
            RegistryLeftoverScanner.ClassifyRegistryConfidence(@"HKLM\SOFTWARE\Mozilla\Mozilla Thunderbird", terms, publisher, exclusions));

        var withFirefox = RegistryLeftoverScanner.FindSharedPublisherConflicts(
            publisherKey, target, publisher, terms, new[] { Firefox() });
        var conflict = Assert.Single(withFirefox);
        Assert.Equal("Mozilla Firefox (x64 en-US)", conflict.OwnerDisplayName);

        // Firefox's own key matched only through "Mozilla", so it's Firefox's.
        Assert.Single(RegistryLeftoverScanner.FindSharedPublisherConflicts(
            @"HKLM\SOFTWARE\Mozilla\Mozilla Firefox", target, publisher, terms, new[] { Firefox() }));

        // The only Mozilla product: still listed for review, with no conflict.
        Assert.Empty(RegistryLeftoverScanner.FindSharedPublisherConflicts(
            publisherKey, target, publisher, terms, Array.Empty<InstalledProgram>()));
        Assert.Empty(RegistryLeftoverScanner.FindSharedPublisherConflicts(
            @"HKLM\SOFTWARE\Mozilla\Mozilla Thunderbird", target, publisher, terms, new[] { Firefox() }));
    }

    [Fact]
    public void MuiCache_rows_carry_the_real_key_and_value_and_start_unticked()
    {
        const string valueName = @"C:\Program Files\Mozilla Thunderbird\thunderbird.exe.FriendlyAppName";
        var item = RegistryLeftoverScanner.CreateMuiCacheLeftover(valueName);

        Assert.Equal(
            @"HKCU\SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache",
            item.RegistryKeyPath);
        Assert.Equal(valueName, item.RegistryValueName);
        Assert.Equal(LeftoverType.RegistryValue, item.Type);
        Assert.False(item.IsSelected);
        Assert.NotEqual(LeftoverConfidence.Safe, item.Confidence);
        Assert.True(RegistryDeletion.TryParseKeyPath(item.RegistryKeyPath, out _));
    }
}
