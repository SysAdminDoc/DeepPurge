using DeepPurge.Core.Tasks;
using Xunit;

namespace DeepPurge.Tests;

public sealed class ScheduledTaskPathTests
{
    [Fact]
    public void Task_actions_resolve_the_way_CreateProcess_reads_them()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var tool = Path.Combine(programFiles, "Vendor", "tool.exe");
        var rundll = Path.Combine(Environment.SystemDirectory, "rundll32.exe");
        bool Exists(string path) =>
            path.Equals(tool, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(rundll, StringComparison.OrdinalIgnoreCase);

        // Quoted, unquoted with spaces, without ".exe", and through an environment variable.
        Assert.False(ScheduledTaskScanner.IsOrphanedAction($"\"{tool}\" -x", Exists));
        Assert.False(ScheduledTaskScanner.IsOrphanedAction($"{tool} -x --silent", Exists));
        Assert.False(ScheduledTaskScanner.IsOrphanedAction($"{tool[..^4]} -x", Exists));
        Assert.False(ScheduledTaskScanner.IsOrphanedAction(@"%ProgramFiles%\Vendor\tool.exe /s", Exists));

        // rundll32 is found in System32; the task isn't orphaned because the host exists.
        Assert.False(ScheduledTaskScanner.IsOrphanedAction($@"rundll32.exe {programFiles}\Vendor\x.dll,Run", Exists));

        // A program that really is gone is still orphaned, quoted or not.
        Assert.True(ScheduledTaskScanner.IsOrphanedAction($@"{programFiles}\Gone\tool.exe -x", Exists));
        Assert.True(ScheduledTaskScanner.IsOrphanedAction($"\"{programFiles}\\Gone\\tool.exe\"", Exists));
    }
}
