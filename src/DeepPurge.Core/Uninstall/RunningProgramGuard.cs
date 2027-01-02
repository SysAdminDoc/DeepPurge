using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Uninstall;

/// <summary>
/// Finds the processes running from a program's install folder, so an
/// uninstall doesn't start with the program open (locked files, forced 3010
/// reboots), and closes them when the user asks.
/// </summary>
public static class RunningProgramGuard
{
    public static IReadOnlyList<RunningProcessInfo> ProcessesOf(InstalledProgram program)
        => ProcessesOf(program, RunningProcessSnapshot.Capture());

    public static IReadOnlyList<RunningProcessInfo> ProcessesOf(
        InstalledProgram program,
        IEnumerable<RunningProcessInfo> snapshot)
    {
        // A drive root or known folder as InstallLocation would match half the
        // machine; the install-folder guard blocks those entries anyway.
        if (!UninstallLaunchPolicy.TryNormalizeFolder(program.InstallLocation, out var folder) ||
            string.Equals(Path.GetPathRoot(folder), folder, StringComparison.OrdinalIgnoreCase) ||
            KnownFolders.IsKnownFolder(folder))
            return Array.Empty<RunningProcessInfo>();

        var prefix = folder + Path.DirectorySeparatorChar;
        return snapshot
            .Where(p => p.ImagePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static string Describe(IReadOnlyList<RunningProcessInfo> processes)
        => string.Join(", ", processes.Select(p => Path.GetFileName(p.ImagePath)).Distinct(StringComparer.OrdinalIgnoreCase));

    public static string BatchSkipReason(IReadOnlyList<RunningProcessInfo> processes)
        => $"It's running ({Describe(processes)}). Close it, then uninstall it on its own.";

    /// <summary>
    /// Asks each process from these image paths to close, waits up to
    /// <paramref name="grace"/>, then ends the ones still running. Returns the
    /// exe names that are still running afterward.
    /// </summary>
    public static async Task<IReadOnlyList<string>> CloseAsync(
        IReadOnlyList<RunningProcessInfo> processes,
        TimeSpan grace,
        CancellationToken ct = default)
    {
        var paths = processes.Select(p => p.ImagePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = ProcessesWithImage(paths);
        foreach (var process in targets)
        {
            try { process.CloseMainWindow(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        var deadline = DateTime.UtcNow + grace;
        while (DateTime.UtcNow < deadline && targets.Any(IsAlive))
            await Task.Delay(250, ct).ConfigureAwait(false);

        foreach (var process in targets.Where(IsAlive))
        {
            try
            {
                process.Kill();
                process.WaitForExit(5_000);
                Log.Info($"Ended {process.ProcessName} (PID {process.Id}) so its program could be uninstalled.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                Log.Warn($"Couldn't end PID {SafeId(process)}: {ex.Message}");
            }
        }

        var still = targets.Where(IsAlive).Select(p => $"{SafeName(p)}.exe").Distinct().ToList();
        foreach (var process in targets) process.Dispose();
        return still;
    }

    private static List<Process> ProcessesWithImage(HashSet<string> paths)
    {
        var matches = new List<Process>();
        foreach (var name in paths.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Process[] candidates;
            try { candidates = Process.GetProcessesByName(name); }
            catch (InvalidOperationException) { continue; }
            foreach (var candidate in candidates)
            {
                string? image = null;
                try { image = candidate.MainModule?.FileName; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                if (image != null && paths.Contains(image)) matches.Add(candidate);
                else candidate.Dispose();
            }
        }
        return matches;
    }

    private static bool IsAlive(Process process)
    {
        try { return !process.HasExited; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static string SafeName(Process process)
    {
        try { return process.ProcessName; } catch (InvalidOperationException) { return "process"; }
    }

    private static int SafeId(Process process)
    {
        try { return process.Id; } catch (InvalidOperationException) { return 0; }
    }
}
