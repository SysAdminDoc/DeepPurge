using DeepPurge.Core.Safety;
using DeepPurge.Core.Shell;
using Xunit;

namespace DeepPurge.Tests;

public class ContextMenuCleanerTests
{
    [Fact]
    public void Commands_resolve_the_way_Windows_runs_them()
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Program Files\Editor\editor.exe",
            Path.Combine(Environment.SystemDirectory, "notepad.exe"),
        };
        bool Exists(string path) => installed.Contains(path);

        Assert.True(ContextMenuCleaner.CommandTargetExists("\"%1\" %*", Exists));
        Assert.True(ContextMenuCleaner.CommandTargetExists("%1 %*", Exists));
        Assert.True(ContextMenuCleaner.CommandTargetExists(@"%SystemRoot%\System32\notepad.exe %1", Exists));
        Assert.True(ContextMenuCleaner.CommandTargetExists("notepad %1", Exists));
        Assert.True(ContextMenuCleaner.CommandTargetExists("\"C:\\Program Files\\Editor\\editor.exe\" --open \"%1\"", Exists));
        Assert.True(ContextMenuCleaner.CommandTargetExists(@"C:\Program Files\Editor\editor.exe ""%1""", Exists));
        Assert.True(ContextMenuCleaner.CommandTargetExists("rundll32.exe shell32.dll,OpenAs_RunDLL %1", Exists));

        Assert.False(ContextMenuCleaner.CommandTargetExists("\"C:\\Program Files\\Gone\\gone.exe\" \"%1\"", Exists));
        Assert.False(ContextMenuCleaner.CommandTargetExists(@"C:\Program Files\Gone\gone.exe %1", Exists));
    }

    [Fact]
    public void Core_executable_verbs_are_exempt_and_protected()
    {
        Assert.True(ContextMenuCleaner.IsCoreVerb("exefile", "open"));
        Assert.True(ContextMenuCleaner.IsCoreVerb("batfile", "anything"));
        Assert.True(ContextMenuCleaner.IsCoreVerb("Directory", "cmd"));
        Assert.False(ContextMenuCleaner.IsCoreVerb("Directory", "VSCode"));
        Assert.False(ContextMenuCleaner.IsCoreVerb("txtfile", "open"));

        Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(@"HKCR\exefile\shell\open\command"));
        Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(@"HKCR\cmdfile"));
        Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(@"HKLM\SOFTWARE\Classes\batfile\shell\runas"));
        Assert.False(SafetyGuard.IsRegistryPathSafeToDelete(@"HKU\S-1-5-21-1-2-3-1001_Classes\comfile\shell\open"));
        Assert.True(SafetyGuard.IsRegistryPathSafeToDelete(@"HKCR\txtfile\shell\open"));
        Assert.True(SafetyGuard.IsRegistryPathSafeToDelete(@"HKCR\exefileviewer\shell\open"));
    }
}
