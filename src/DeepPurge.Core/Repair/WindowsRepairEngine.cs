using System.ComponentModel;
using System.ServiceProcess;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Repair;

public enum RepairOperation
{
    SfcScan,
    DismScanHealth,
    DismRestoreHealth,
    DismComponentCleanup,
    DismResetBase,
    ChkDsk,
    RebuildFontCache,
    RebuildIconCache,
    WingetRepair,
    MsiRepair,
}

public class RepairResult
{
    public RepairOperation Operation { get; set; }
    public int ExitCode { get; set; }
    public string Output { get; set; } = "";
    public TimeSpan Elapsed { get; set; }
    public bool Success => ExitCode == 0;
}

/// <summary>
/// Runs Microsoft-supplied Windows repair tools with live output capture.
/// </summary>
public class WindowsRepairEngine
{
    /// <summary>
    /// Whether the operation can change the system. Only DISM /ScanHealth
    /// just reads; sfc /scannow repairs files and chkdsk /scan queues fixes,
    /// so Preview skips every other operation.
    /// </summary>
    public static bool ChangesSystem(RepairOperation op) => op != RepairOperation.DismScanHealth;

    public async Task<RepairResult> RunAsync(
        RepairOperation op,
        IProgress<string>? log = null,
        string? argExtra = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new RepairResult { Operation = op };

        if (op is RepairOperation.RebuildFontCache or RepairOperation.RebuildIconCache)
        {
            var buffer = new StringBuilder();
            IProgress<string> combined = new Progress<string>(line =>
            {
                buffer.AppendLine(line);
                log?.Report(line);
            });
            result.ExitCode = op == RepairOperation.RebuildFontCache
                ? await RebuildFontCacheAsync(combined, FontCacheHost.Windows, ct).ConfigureAwait(false)
                : await RebuildIconCacheAsync(combined, ct).ConfigureAwait(false);
            sw.Stop();
            result.Elapsed = sw.Elapsed;
            result.Output = buffer.ToString();
            return result;
        }

        var command = ResolveCommand(op, argExtra);
        var run = await ExternalProcessRunner.RunAsync(command, log, ct).ConfigureAwait(false);
        result.ExitCode = run.Status switch
        {
            ExternalProcessStatus.Ok or ExternalProcessStatus.FailedExitCode => run.ExitCode,
            ExternalProcessStatus.Canceled => -1,
            ExternalProcessStatus.StartFailed => -2,
            ExternalProcessStatus.TimedOut => -4,
            _ => -3,
        };

        if (run.Status == ExternalProcessStatus.Canceled) log?.Report("[cancelled]");
        if (run.Status == ExternalProcessStatus.TimedOut) log?.Report("[timeout]");
        if (run.Status == ExternalProcessStatus.StartFailed)
        {
            log?.Report($"[error] Could not launch '{command.FileName}': {run.StartError}");
            Log.Warn($"WindowsRepairEngine: {run.StartError}");
        }

        sw.Stop();
        result.Elapsed = sw.Elapsed;
        result.Output = run.CombinedOutput;
        return result;
    }

    private static ExternalProcessCommand ResolveCommand(RepairOperation op, string? extra) => op switch
    {
        RepairOperation.SfcScan => LongRepairCommand("sfc.exe", "/scannow"),
        RepairOperation.DismScanHealth => LongRepairCommand("DISM.exe", "/Online", "/Cleanup-Image", "/ScanHealth"),
        RepairOperation.DismRestoreHealth => LongRepairCommand("DISM.exe", "/Online", "/Cleanup-Image", "/RestoreHealth"),
        RepairOperation.DismComponentCleanup => LongRepairCommand("DISM.exe", "/Online", "/Cleanup-Image", "/StartComponentCleanup"),
        RepairOperation.DismResetBase => LongRepairCommand("DISM.exe", "/Online", "/Cleanup-Image", "/StartComponentCleanup", "/ResetBase"),
        RepairOperation.ChkDsk => LongRepairCommand("chkdsk.exe", Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:", "/scan"),
        RepairOperation.WingetRepair => PackageManagerExecutableResolver.CreateCommand(
            "winget",
            new[] { "repair", SanitizeToken(extra), "--silent" },
            TimeSpan.FromHours(2)),
        RepairOperation.MsiRepair => LongRepairCommand("msiexec.exe", "/fa", SanitizeProductCode(extra), "/qn"),
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private static ExternalProcessCommand LongRepairCommand(string fileName, params string[] args)
        => new(WindowsExecutableResolver.ResolveSystemHelper(fileName))
        {
            Arguments = args,
            Timeout = TimeSpan.FromHours(2),
            OutputLimitChars = 512 * 1024,
            ErrorLimitChars = 256 * 1024,
        };

    /// <summary>
    /// What the font cache repair needs from the machine, so a test can stand
    /// in for the services. <c>StopService</c> returns null once the service
    /// is stopped or isn't installed, otherwise why it's still running.
    /// </summary>
    internal sealed record FontCacheHost(
        Func<string, CancellationToken, Task<string?>> StopService,
        Func<string, CancellationToken, Task<string?>> StartService,
        IReadOnlyList<string> CacheFolders)
    {
        internal static FontCacheHost Windows
        {
            get
            {
                var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                return new FontCacheHost(
                    StopWindowsServiceAsync,
                    StartWindowsServiceAsync,
                    new[]
                    {
                        Path.Combine(windir, "ServiceProfiles", "LocalService", "AppData", "Local"),
                        Path.Combine(windir, "System32"),
                    });
            }
        }
    }

    private static readonly string[] FontCacheServices = { "FontCache", "FontCache3.0.0.0" };

    internal static async Task<int> RebuildFontCacheAsync(
        IProgress<string> log,
        FontCacheHost host,
        CancellationToken ct)
    {
        log.Report("Stopping FontCache services...");
        var stopFailures = new List<string>();
        foreach (var service in FontCacheServices)
        {
            var failure = await host.StopService(service, ct).ConfigureAwait(false);
            if (failure == null) continue;
            stopFailures.Add(service);
            log.Report($"[error] {service} didn't stop: {failure}");
        }

        var found = 0;
        var removed = 0;
        foreach (var dir in host.CacheFolders)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                if (!name.StartsWith("FontCache", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("FNTCACHE.DAT", StringComparison.OrdinalIgnoreCase))
                    continue;
                found++;
                if (HandleBoundFileOperations.DeleteFileWithinScope(file, dir, out var reason))
                {
                    removed++;
                    log.Report($"deleted {name}");
                }
                else
                {
                    log.Report($"skip {name}: {reason}");
                }
            }
        }

        log.Report($"Removed {removed} of {Plural.Of(found, "cache file")}. Restarting FontCache...");
        var startFailure = await host.StartService("FontCache", ct).ConfigureAwait(false);
        if (startFailure != null)
            log.Report($"[error] FontCache didn't start again: {startFailure}");

        if (found > 0 && removed == 0)
            log.Report(found == 1
                ? "[error] The font cache file couldn't be removed, so the cache wasn't rebuilt."
                : $"[error] None of the {found} font cache files could be removed, so the cache wasn't rebuilt.");
        return stopFailures.Count > 0 || (found > 0 && removed == 0) || startFailure != null ? 1 : 0;
    }

    private static async Task<string?> StopWindowsServiceAsync(string name, CancellationToken ct)
    {
        try
        {
            using var service = new ServiceController(name);
            if (!IsInstalled(service)) return null;
            if (service.Status == ServiceControllerStatus.Stopped) return null;
            if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
            await Task.Run(
                () => service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)),
                ct).ConfigureAwait(false);
            return null;
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return "it was still stopping after 30 seconds.";
        }
        catch (InvalidOperationException ex)
        {
            return ex.InnerException?.Message ?? ex.Message;
        }
    }

    private static async Task<string?> StartWindowsServiceAsync(string name, CancellationToken ct)
    {
        try
        {
            using var service = new ServiceController(name);
            if (!IsInstalled(service) || service.Status == ServiceControllerStatus.Running) return null;
            if (service.Status != ServiceControllerStatus.StartPending) service.Start();
            await Task.Run(
                () => service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)),
                ct).ConfigureAwait(false);
            return null;
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return "it was still starting after 30 seconds.";
        }
        catch (InvalidOperationException ex)
        {
            return ex.InnerException?.Message ?? ex.Message;
        }
    }

    /// <summary>A service that isn't installed throws on its first status read.</summary>
    private static bool IsInstalled(ServiceController service)
    {
        try
        {
            _ = service.Status;
            return true;
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            return false;
        }
    }

    private static async Task<int> RebuildIconCacheAsync(IProgress<string> log, CancellationToken ct)
    {
        log.Report("Stopping Explorer...");
        await RunShort(log, "taskkill.exe", "/f /im explorer.exe", ct).ConfigureAwait(false);

        var local = UserContext.Current.LocalAppData;
        var explorerDir = Path.Combine(local, "Microsoft", "Windows", "Explorer");

        var victims = new List<string>();
        try
        {
            if (Directory.Exists(explorerDir))
            {
                victims.AddRange(Directory.EnumerateFiles(explorerDir, "iconcache_*.db"));
                victims.AddRange(Directory.EnumerateFiles(explorerDir, "thumbcache_*.db"));
            }

            var legacyIcon = Path.Combine(local, "IconCache.db");
            if (File.Exists(legacyIcon)) victims.Add(legacyIcon);
        }
        catch (Exception ex) { log.Report($"enumerate: {ex.Message}"); }

        var removed = 0;
        foreach (var victim in victims)
        {
            try
            {
                if (!HandleBoundFileOperations.DeleteFileWithinScope(
                        victim,
                        local,
                        out var reason))
                    throw new IOException(reason);
                removed++;
                log.Report($"deleted {Path.GetFileName(victim)}");
            }
            catch (Exception ex) { log.Report($"skip {Path.GetFileName(victim)}: {ex.Message}"); }
        }

        log.Report($"Removed {Plural.Of(removed, "cache file")}. Restarting Explorer...");
        try
        {
            // Winlogon restarts a killed shell under the signed-in user's own
            // token. Starting it from here would run it elevated, and under
            // Administrator Protection as another account, so only step in
            // when it hasn't come back.
            var session = Process.GetCurrentProcess().SessionId;
            for (var waited = 0; waited < 10; waited++)
            {
                if (Process.GetProcessesByName("explorer").Any(p => p.SessionId == session))
                    return 0;
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            Process.Start(new ProcessStartInfo(
                WindowsExecutableResolver.ResolveSystemHelper("explorer.exe"))
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            log.Report($"restart explorer: {ex.Message}");
            return 1;
        }

        return 0;
    }

    private static async Task RunShort(IProgress<string> log, string exe, string args, CancellationToken ct)
    {
        try
        {
            var result = await ExternalProcessRunner.RunAsync(new ExternalProcessCommand(exe)
            {
                Arguments = SplitShortArgs(args),
                Timeout = TimeSpan.FromSeconds(60),
            }, ct: ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(result.CombinedOutput))
                log.Report(result.CombinedOutput);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.Report($"{exe}: {ex.Message}"); }
    }

    private static IReadOnlyList<string> SplitShortArgs(string args)
        => args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string SanitizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "\"\"";
        var clean = new string(raw.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return clean.Length == 0 ? "\"\"" : clean;
    }

    private static string SanitizeProductCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "\"\"";
        var match = Regex.Match(
            raw,
            @"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}");
        return match.Success ? match.Value : "\"\"";
    }
}
