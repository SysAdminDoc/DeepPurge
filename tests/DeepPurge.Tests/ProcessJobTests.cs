using System.Diagnostics;
using DeepPurge.Core.Execution;
using Xunit;

namespace DeepPurge.Tests;

public class ProcessJobTests
{
    [Fact]
    public async Task Wait_covers_a_child_the_launched_process_leaves_running()
    {
        using var job = new ProcessJob();
        // Like an NSIS stub: pause, start a longer-running copy, exit.
        var psi = new ProcessStartInfo("cmd.exe", "/d /c \"ping -n 2 127.0.0.1 >nul & start \"\" /b ping -n 4 127.0.0.1 >nul\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var stub = Process.Start(psi)!;
        Assert.True(job.TryAssign(stub, out var reason), reason);

        await stub.WaitForExitAsync();
        var afterStub = Stopwatch.StartNew();
        Assert.True(job.ActiveProcessCount > 0);

        Assert.True(await job.WaitUntilEmptyAsync(TimeSpan.FromSeconds(20), CancellationToken.None));
        Assert.True(afterStub.Elapsed >= TimeSpan.FromSeconds(1.5), $"job emptied after {afterStub.Elapsed}");
        Assert.Equal(0, job.ActiveProcessCount);
    }
}
