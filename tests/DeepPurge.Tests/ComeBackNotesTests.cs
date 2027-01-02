using System.Text.Json;
using DeepPurge.Core.Browsers;
using DeepPurge.Core.FileSystem;
using Xunit;

namespace DeepPurge.Tests;

public sealed class ComeBackNotesTests
{
    [Fact]
    public void Syncing_browser_profiles_and_OneDrive_install_folders_get_a_note()
    {
        static bool Chromium(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return BrowserExtensionScanner.ChromiumProfileSyncs(doc.RootElement);
        }

        Assert.True(Chromium("""{"sync":{"has_setup_completed":true}}"""));
        Assert.False(Chromium("""{"sync":{"has_setup_completed":true,"keep_everything_synced":false,"extensions":false}}"""));
        Assert.False(Chromium("""{"extensions":{"settings":{}}}"""));

        Assert.True(BrowserExtensionScanner.FirefoxProfileSyncs("user_pref(\"services.sync.username\", \"a@b.c\");\n"));
        Assert.False(BrowserExtensionScanner.FirefoxProfileSyncs(
            "user_pref(\"services.sync.username\", \"a@b.c\");\nuser_pref(\"services.sync.engine.addons\", false);\n"));
        Assert.False(BrowserExtensionScanner.FirefoxProfileSyncs("user_pref(\"browser.startup.page\", 3);\n"));

        var roots = new[] { @"C:\Users\pat\OneDrive" };
        Assert.Contains("OneDrive", OneDriveFolders.ReinstallNote(@"C:\Users\pat\OneDrive\Apps\Tool", roots));
        Assert.Equal(string.Empty, OneDriveFolders.ReinstallNote(@"C:\Users\pat\OneDriveBackup\Tool", roots));
        Assert.Equal(string.Empty, OneDriveFolders.ReinstallNote(@"C:\Program Files\Tool", roots));
    }
}
