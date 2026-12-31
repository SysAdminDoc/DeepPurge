using DeepPurge.Core.Models;
using DeepPurge.Core.Uninstall;
using Xunit;

namespace DeepPurge.Tests;

public sealed class BulkUninstallSelectionTests
{
    [Fact]
    public void A_tick_hidden_by_the_search_is_never_acted_on()
    {
        var a = new InstalledProgram { DisplayName = "Alpha Tool", IsSelected = true };
        var b = new InstalledProgram { DisplayName = "Beta Tool", IsSelected = true };
        var c = new InstalledProgram { DisplayName = "Beta Helper" };

        // The user ticked A, then searched "Beta": B and C are on screen.
        var (visible, hidden) = BulkUninstallSelection.Split(new[] { a, b, c }, new[] { b, c });

        Assert.Equal(new[] { b }, visible);
        Assert.Equal(1, hidden);
        Assert.Contains("1 ticked program hidden", BulkUninstallSelection.HiddenNote(hidden));
        Assert.True(a.IsSelected);
    }
}
