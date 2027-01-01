using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;

namespace DeepPurge.App;

public partial class App : Application
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private static readonly NativeLibraryCheck NativeCheck;

    static App()
    {
        SetDllDirectory("");
        NativeLibraryGuard.RestrictDllSearchPath();
        // Runs before WPF loads its native DLLs. A mismatch stops here, before
        // any of those DLLs (or WPF itself) can load, so the error box comes
        // straight from user32 rather than a WPF window.
        NativeCheck = NativeLibraryGuard.VerifyAndPreload();
        if (NativeCheck.ManifestPresent && !NativeCheck.Verified)
        {
            MessageBoxW(
                IntPtr.Zero,
                $"DeepPurge stopped before loading its native DLLs.\n\n{NativeCheck.Message}",
                "DeepPurge",
                0x10 /* MB_ICONERROR */);
            Environment.Exit(1);
        }
    }

    // Single source of truth: the running assembly's version. Avoids the old
    // duplicated-string problem where csproj, manifest, and this hardcoded
    // const could silently disagree after a release bump.
    private static readonly string Version =
        (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0)).ToString(3);

    // Lazy — must NOT eagerly evaluate DataPaths during class load, because
    // a TypeInitializationException from DataPaths/UserIdentity P/Invoke
    // kills the process before any exception handler is wired up. That
    // manifests as "cursor spins for a second, then nothing — no window,
    // no error, no crash log."
    private static readonly Lazy<string> _crashLogDir = new(() =>
    {
        try { return DataPaths.Logs; }
        catch { return Path.Combine(Path.GetTempPath(), "DeepPurge", "Logs"); }
    });
    private static string CrashLogDir => _crashLogDir.Value;

    // Fallback log path that never touches DataPaths. Guaranteed to work
    // even when DataPaths/UserIdentity init itself is the thing that threw.
    private static string FallbackCrashLogDir
        => Path.Combine(Path.GetTempPath(), "DeepPurge", "Logs");

    public string? StartupTargetPath { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Wire global exception handlers FIRST — before calling *anything*
        // that could throw (including base.OnStartup, ThemeManager, DataPaths).
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            base.OnStartup(e);

            if (!IsRunningAsAdministrator())
            {
                MessageBox.Show(
                    "DeepPurge requires administrator privileges.\nPlease run as administrator.",
                    $"DeepPurge v{Version}",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }

            if (NativeCheck.ManifestPresent)
                Log.Info($"Native DLL check: {NativeCheck.Message}");
            else
                Log.Warn($"Native DLL check skipped: {NativeCheck.Message}");
            _ = Task.Run(() =>
            {
                var modules = SelfTest.CheckLoadedModuleFolders();
                if (modules.Status != SelfTestStatus.Ok)
                    Log.Warn($"{modules.Check}: {modules.Detail} {modules.Hint}");
            });

            for (int i = 0; i < e.Args.Length; i++)
            {
                if (e.Args[i].Equals("--target", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
                    StartupTargetPath = e.Args[i + 1];
            }

            try
            {
                ThemeManager.ApplySavedOrDefault();
            }
            catch (Exception ex)
            {
                // Theme load failure must not prevent launch. Fall through with
                // whatever theme XAML embedded as the default.
                LogCrash(ex, "ThemeInit");
            }
        }
        catch (Exception ex)
        {
            // Last-resort safety net. If we get here, something fundamental blew up
            // during startup (DataPaths init, XAML resource load, etc.). Show the
            // error so users can report it instead of seeing nothing at all.
            var logDir = LogCrash(ex, "Startup");
            try
            {
                MessageBox.Show(
                    $"DeepPurge failed to start:\n\n{ex.Message}\n\n" +
                    $"{CrashLogNote(logDir)}\n\n" +
                    $"Full exception:\n{ex}",
                    $"DeepPurge v{Version} — Startup Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch { /* MessageBox itself failing means no display at all — nothing more we can do */ }
            Shutdown(1);
        }
    }

    private static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logDir = LogCrash(e.Exception, "UI");
        try
        {
            MessageBox.Show(
                $"An unexpected error occurred:\n\n{e.Exception.Message}\n\n{CrashLogNote(logDir)}",
                $"DeepPurge v{Version}",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch { /* display is best-effort */ }
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        => LogCrash(e.ExceptionObject as Exception, "Domain");

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash(e.Exception, "Task");
        e.SetObserved();
    }

    /// <summary>
    /// Writes the crash log and returns the folder it went to, or null when
    /// neither folder could take it.
    /// </summary>
    private static string? LogCrash(Exception? ex, string source)
    {
        if (ex == null) return null;
        var content = $"[{DateTime.Now:O}] {source} exception in DeepPurge v{Version}{Environment.NewLine}{ex}";
        var fileName = $"crash_{DateTime.Now:yyyyMMdd_HHmmss}.log";

        // Try the normal DataPaths-routed log directory first.
        if (TryWriteCrashLog(CrashLogDir, fileName, content)) return CrashLogDir;

        // Fallback to %TEMP%\DeepPurge\Logs — always writable, even when
        // DataPaths itself is the thing that threw.
        return TryWriteCrashLog(FallbackCrashLogDir, fileName, content) ? FallbackCrashLogDir : null;
    }

    private static string CrashLogNote(string? logDir) => logDir == null
        ? "No crash log could be written."
        : $"A crash log was written to:\n{logDir}";

    private static bool TryWriteCrashLog(string dir, string fileName, string content)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, fileName), content);
            return true;
        }
        catch { return false; }
    }
}
