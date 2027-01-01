using DeepPurge.Core.Security;
using Xunit;

namespace DeepPurge.Tests;

public sealed class DigitalSignatureInspectorTests
{
    // These ship with no embedded signature on current Windows; the system
    // catalogs are what sign them.
    [Theory]
    [InlineData("System", "msiexec.exe")]
    [InlineData("System", "svchost.exe")]
    [InlineData("Windows", "explorer.exe")]
    public void Catalog_signed_windows_files_report_signed_by_microsoft(string folder, string name)
    {
        var dir = folder == "System"
            ? Environment.SystemDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var path = Path.Combine(dir, name);
        DigitalSignatureInspector.ClearCache();

        var info = DigitalSignatureInspector.Inspect(path);

        Assert.Equal(SignatureStatus.Signed, info.Status);
        Assert.NotNull(info.Subject);
        Assert.StartsWith("Microsoft", info.Subject);
    }
}
