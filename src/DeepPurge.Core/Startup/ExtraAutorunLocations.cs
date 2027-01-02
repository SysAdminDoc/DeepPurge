using System.Management;
using DeepPurge.Core.Diagnostics;
using global::Microsoft.Win32;

namespace DeepPurge.Core.Startup;

/// <summary>
/// Autorun locations beyond Run keys, startup folders, services and tasks,
/// the ones Sysinternals Autoruns also checks: image hijacks (IFEO Debugger),
/// Winlogon Shell and Userinit, AppInit_DLLs, Active Setup StubPath, Session
/// Manager BootExecute, and WMI event consumers. All report-only.
/// </summary>
internal static class ExtraAutorunLocations
{
    private const string Ifeo = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string IfeoWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string Winlogon = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
    private const string Windows = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows";
    private const string WindowsWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Windows";
    private const string ActiveSetup = @"SOFTWARE\Microsoft\Active Setup\Installed Components";
    private const string ActiveSetupWow = @"SOFTWARE\WOW6432Node\Microsoft\Active Setup\Installed Components";
    private const string SessionManager = @"SYSTEM\CurrentControlSet\Control\Session Manager";

    /// <summary>Reads every registry location under <paramref name="machine"/> (HKLM, or a test root).</summary>
    internal static List<AutorunEntry> ReadRegistry(RegistryKey machine, string hivePrefix, List<ScanIssue> failures)
    {
        var entries = new List<AutorunEntry>();
        Guard(failures, "ifeo", () => ReadImageHijacks(machine, Ifeo, hivePrefix, "Image hijack (IFEO)", entries));
        Guard(failures, "ifeo-wow64", () => ReadImageHijacks(machine, IfeoWow, hivePrefix, "Image hijack (IFEO, 32-bit)", entries));
        Guard(failures, "winlogon", () => ReadWinlogon(machine, hivePrefix, entries));
        Guard(failures, "appinit", () => ReadAppInit(machine, Windows, hivePrefix, "AppInit_DLLs", entries));
        Guard(failures, "appinit-wow64", () => ReadAppInit(machine, WindowsWow, hivePrefix, "AppInit_DLLs (32-bit)", entries));
        Guard(failures, "active-setup", () => ReadActiveSetup(machine, ActiveSetup, hivePrefix, "Active Setup", entries));
        Guard(failures, "active-setup-wow64", () => ReadActiveSetup(machine, ActiveSetupWow, hivePrefix, "Active Setup (32-bit)", entries));
        Guard(failures, "boot-execute", () => ReadBootExecute(machine, hivePrefix, entries));
        return entries;
    }

    /// <summary>Command-line and script consumers bound in <c>root\subscription</c>.</summary>
    internal static List<AutorunEntry> ReadWmiConsumers(List<ScanIssue> failures)
    {
        var entries = new List<AutorunEntry>();
        Guard(failures, "wmi-commandline", () =>
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\subscription", "SELECT Name, CommandLineTemplate, ExecutablePath FROM CommandLineEventConsumer");
            foreach (var item in searcher.Get())
            {
                using (item)
                {
                    var command = item["CommandLineTemplate"] as string;
                    if (string.IsNullOrWhiteSpace(command)) command = item["ExecutablePath"] as string;
                    entries.Add(Entry(item["Name"] as string ?? "(unnamed)", command ?? "", "WMI command-line consumer",
                        @"WMI root\subscription\CommandLineEventConsumer", AutorunType.WmiEventConsumer));
                }
            }
        });
        Guard(failures, "wmi-script", () =>
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\subscription", "SELECT Name, ScriptFileName, ScriptingEngine FROM ActiveScriptEventConsumer");
            foreach (var item in searcher.Get())
            {
                using (item)
                {
                    var file = item["ScriptFileName"] as string;
                    var command = string.IsNullOrWhiteSpace(file) ? $"({item["ScriptingEngine"]} script text)" : file;
                    entries.Add(Entry(item["Name"] as string ?? "(unnamed)", command, "WMI script consumer",
                        @"WMI root\subscription\ActiveScriptEventConsumer", AutorunType.WmiEventConsumer));
                }
            }
        });
        return entries;
    }

    private static void ReadImageHijacks(RegistryKey machine, string path, string prefix, string location, List<AutorunEntry> entries)
    {
        using var root = machine.OpenSubKey(path);
        if (root == null) return;
        foreach (var exe in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(exe);
            if (key?.GetValue("Debugger") is string debugger && debugger.Trim().Length > 0)
                entries.Add(Entry(exe, debugger, location, $@"{prefix}\{path}\{exe}", AutorunType.ImageHijack));
        }
    }

    private static void ReadWinlogon(RegistryKey machine, string prefix, List<AutorunEntry> entries)
    {
        using var key = machine.OpenSubKey(Winlogon);
        if (key == null) return;
        foreach (var name in new[] { "Shell", "Userinit" })
        {
            if (key.GetValue(name) is not string value) continue;
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                entries.Add(Entry(name, part, "Winlogon", $@"{prefix}\{Winlogon}", AutorunType.Winlogon));
        }
    }

    private static void ReadAppInit(RegistryKey machine, string path, string prefix, string location, List<AutorunEntry> entries)
    {
        using var key = machine.OpenSubKey(path);
        if (key?.GetValue("AppInit_DLLs") is not string dlls) return;
        var loads = key.GetValue("LoadAppInit_DLLs") is int flag && flag != 0;
        foreach (var dll in dlls.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = Entry(Path.GetFileName(dll.Trim('"')), dll.Trim('"'), location, $@"{prefix}\{path}", AutorunType.AppInitDll);
            entry.IsEnabled = loads;
            entries.Add(entry);
        }
    }

    private static void ReadActiveSetup(RegistryKey machine, string path, string prefix, string location, List<AutorunEntry> entries)
    {
        using var root = machine.OpenSubKey(path);
        if (root == null) return;
        foreach (var id in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(id);
            if (key?.GetValue("StubPath") is not string stub || stub.Trim().Length == 0) continue;
            var name = key.GetValue("") as string;
            var entry = Entry(string.IsNullOrWhiteSpace(name) ? id : name, stub, location, $@"{prefix}\{path}\{id}", AutorunType.ActiveSetup);
            entry.IsEnabled = key.GetValue("IsInstalled") is not int installed || installed != 0;
            entries.Add(entry);
        }
    }

    private static void ReadBootExecute(RegistryKey machine, string prefix, List<AutorunEntry> entries)
    {
        using var key = machine.OpenSubKey(SessionManager);
        if (key?.GetValue("BootExecute") is not string[] commands) return;
        foreach (var command in commands.Where(c => !string.IsNullOrWhiteSpace(c)))
            entries.Add(Entry(command.Split(' ', 2)[0], command, "Boot execute", $@"{prefix}\{SessionManager}", AutorunType.BootExecute));
    }

    private static AutorunEntry Entry(string name, string command, string location, string registryPath, AutorunType type)
        => new()
        {
            Name = name,
            Command = command,
            Location = location,
            RegistryPath = registryPath,
            Type = type,
            IsEnabled = true,
            Description = "Listed for review only. DeepPurge doesn't change this location.",
        };

    private static void Guard(List<ScanIssue> failures, string source, Action read)
    {
        try { read(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures.Add(new ScanIssue($"autorun:{source}", ex.Message, ex.GetType().Name));
        }
    }
}
