using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Shell;
using global::Microsoft.Win32;
using Xunit;

namespace DeepPurge.Tests;

public class ShellExtensionRegistrarTests : IDisposable
{
    private const string VerbKey = @"Software\Classes\exefile\shell\DeepPurge";
    private readonly string _backupRoot = Path.Combine(Path.GetTempPath(), "DeepPurgeTests", Guid.NewGuid().ToString("N"));
    private readonly RegistryBackupStore _backupStore;
    private readonly IDisposable _manifestScope;

    public ShellExtensionRegistrarTests()
    {
        _backupStore = new RegistryBackupStore(_backupRoot, requireTrustedAcl: false);
        _manifestScope = DeletionManifest.UseManifestPathForTests(Path.Combine(_backupRoot, "deletions-test.jsonl"));
    }

    public void Dispose()
    {
        _manifestScope.Dispose();
        try { Directory.Delete(_backupRoot, recursive: true); } catch { }
    }

    [Fact]
    public void Unregister_removes_the_verb_Register_added_and_nothing_else_under_exefile()
    {
        Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(@"HKCR\exefile\shell\open"));
        Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(@"HKCR\exefile\shell"));
        Assert.True(SafetyGuard.IsRegistryPathSafeToDelete(@"HKCR\exefile\shell\DeepPurge\command"));

        var previous = ReadVerb();
        try
        {
            Assert.True(ShellExtensionRegistrar.Register(Environment.ProcessPath!));
            Assert.True(ShellExtensionRegistrar.IsRegistered());

            Assert.True(ShellExtensionRegistrar.Unregister(_backupStore));

            Assert.False(ShellExtensionRegistrar.IsRegistered());
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(VerbKey, throwOnMissingSubKey: false);
            if (previous is { } verb)
            {
                using var menu = Registry.CurrentUser.CreateSubKey(VerbKey);
                menu.SetValue("", verb.Label);
                menu.SetValue("Icon", verb.Icon);
                using var command = Registry.CurrentUser.CreateSubKey(VerbKey + @"\command");
                command.SetValue("", verb.Command);
            }
        }
    }

    private static (string Label, string Icon, string Command)? ReadVerb()
    {
        using var menu = Registry.CurrentUser.OpenSubKey(VerbKey);
        if (menu == null) return null;
        using var command = menu.OpenSubKey("command");
        return ((string?)menu.GetValue("") ?? "", (string?)menu.GetValue("Icon") ?? "", (string?)command?.GetValue("") ?? "");
    }
}
