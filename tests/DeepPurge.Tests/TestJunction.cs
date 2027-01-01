using System.Diagnostics;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

/// <summary>Creates a directory junction with <c>mklink /J</c>, which needs no special privilege.</summary>
internal static class TestJunction
{
    public static void Create(string link, string target)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "/c", "mklink", "/J", link, target })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(10_000), "mklink /J timed out");
        Assert.True(Directory.Exists(link) && SafetyGuard.IsReparsePoint(link), $"mklink /J failed: {error}");
    }
}
