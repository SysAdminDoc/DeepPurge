using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeepPurge.Core.Registry;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Shell;

public class ContextMenuEntry : INotifyPropertyChanged
{
    private bool _isSelected;

    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string RegistryPath { get; set; } = "";
    public string Location { get; set; } = "";
    public bool IsOrphaned { get; set; }
    public string Status => IsOrphaned ? "Orphaned" : "Valid";
    public bool IsProtected => !SafetyGuard.IsRegistryPathSafeToDelete($"HKCR\\{RegistryPath}");
    public bool MutationSupported => IsOrphaned && !IsProtected;

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class ContextMenuCleaner
{
    private static readonly string[] ShellLocations =
    {
        @"*\shell",                                             // All files (verbs)
        @"*\shellex\ContextMenuHandlers",                       // All files (handlers)
        @"Directory\shell",                                     // Folders
        @"Directory\shellex\ContextMenuHandlers",               // Folders (handlers)
        @"Directory\Background\shell",                          // Folder background
        @"Directory\Background\shellex\ContextMenuHandlers",    // Folder background (handlers)
        @"Drive\shell",                                         // Drives
        @"DesktopBackground\shell",                             // Desktop
        @"DesktopBackground\shellex\ContextMenuHandlers",       // Desktop (handlers)
    };

    /// <summary>
    /// Commands that always resolve through a system executable — we don't
    /// treat these as orphaned even if File.Exists can't resolve them.
    /// </summary>
    private static readonly string[] SystemCommandMarkers =
    {
        "rundll32", "cmd.exe", "powershell", "pwsh",
        "explorer.exe", "msiexec", "mmc.exe", "%systemroot%",
    };

    /// <summary>Types whose every verb belongs to Windows; their commands run the file itself.</summary>
    private static readonly HashSet<string> SystemOnlyProgIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "exefile", "batfile", "cmdfile", "comfile",
    };

    /// <summary>Shared types that third-party verbs also use; only Windows' own verb names are exempt.</summary>
    private static readonly HashSet<string> SharedCoreProgIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "*", "Directory", "Folder", "Drive", "AllFilesystemObjects", "DesktopBackground",
    };

    private static readonly HashSet<string> CoreVerbNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "runas", "runasuser", "explore", "find", "edit", "print", "printto",
        "opennewprocess", "opennewtab", "opennewwindow", "cmd", "Powershell", "pintohome",
    };

    /// <summary>True for a Windows verb on a core file type, which is never reported as orphaned.</summary>
    internal static bool IsCoreVerb(string progId, string verb)
        => SystemOnlyProgIds.Contains(progId) ||
           (SharedCoreProgIds.Contains(progId) && CoreVerbNames.Contains(verb));

    public static List<ContextMenuEntry> ScanContextMenuEntries()
        => ScanContextMenuEntriesDetailed().Items.ToList();

    public static ScanResult<ContextMenuEntry> ScanContextMenuEntriesDetailed(
        CancellationToken ct = default)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var entries = new List<ContextMenuEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<ScanIssue>();
        var warnings = new List<string>();

        try
        {
            foreach (var path in ShellLocations)
            {
                ct.ThrowIfCancellationRequested();
                ScanShellKey(entries, seen, path, FriendlyLocation(path), failures, warnings, ct);
            }

            ct.ThrowIfCancellationRequested();
            ScanFileTypeShellEntries(entries, seen, failures, warnings, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            warnings.Add("Context-menu scan was cancelled; entries collected so far were retained.");
        }
        catch (Exception ex)
        {
            failures.Add(new ScanIssue("context-menu", ex.Message, ex.GetType().Name));
        }

        var result = ScanResult<ContextMenuEntry>.Create(
            "context-menu",
            entries,
            failures,
            warnings,
            stopwatch.Elapsed,
            isCancelled: ct.IsCancellationRequested);
        ScanDiagnosticsLedger.Record("context-menu", result);
        return result;
    }

    public static int RemoveOrphanedEntries(IEnumerable<ContextMenuEntry> entries)
        => RemoveOrphanedEntriesDetailed(entries).Count(result => result.Succeeded);

    public static IReadOnlyList<AdministrativeMutationResult> RemoveOrphanedEntriesDetailed(
        IEnumerable<ContextMenuEntry> entries,
        bool dryRun = false)
    {
        var results = new List<AdministrativeMutationResult>();
        foreach (var entry in entries.Where(e => e.IsSelected && e.IsOrphaned))
        {
            var target = $"HKCR\\{entry.RegistryPath}";
            if (entry.IsProtected)
            {
                results.Add(AdministrativeMutationPolicy.Skipped(
                    "context-menu-delete",
                    target,
                    "Present",
                    "Protected shell registry path."));
                continue;
            }

            try
            {
                var deletion = RegistryDeletion.DeleteKeyTree(
                    target,
                    "contextmenu-delete",
                    dryRun);
                var rollback = System.Text.Json.JsonSerializer.Serialize(new
                {
                    deletion.BackupPath,
                    deletion.OperationId,
                    deletion.BackupSha256,
                });
                results.Add(deletion.Status switch
                {
                    RegistryDeletionStatus.Deleted => ChangedContextMenuResult(target, rollback),
                    RegistryDeletionStatus.DryRun => AdministrativeMutationPolicy.Preview(
                        "context-menu-delete",
                        target,
                        "Present",
                        "Absent (planned)",
                        rollback),
                    RegistryDeletionStatus.SkippedUnsafePath => AdministrativeMutationPolicy.Skipped(
                        "context-menu-delete",
                        target,
                        "Present",
                        "Protected shell registry path."),
                    RegistryDeletionStatus.SkippedMissing => AdministrativeMutationPolicy.Skipped(
                        "context-menu-delete",
                        target,
                        "Absent",
                        "The shell registration is already absent."),
                    _ => AdministrativeMutationPolicy.Failed(
                        "context-menu-delete",
                        target,
                        "Present",
                        deletion.ErrorMessage ?? deletion.Status.ToString(),
                        rollback),
                });
            }
            catch (Exception ex)
            {
                results.Add(AdministrativeMutationPolicy.Failed(
                    "context-menu-delete",
                    target,
                    "Present",
                    ex.Message));
            }
        }
        return results;
    }

    private static AdministrativeMutationResult ChangedContextMenuResult(
        string target,
        string rollback)
    {
        SystemRefreshNotifier.NotifyShellChanged();
        return AdministrativeMutationPolicy.Changed(
            "context-menu-delete",
            target,
            "Present",
            "Absent",
            rollback);
    }

    // ═══════════════════════════════════════════════════════

    private static void ScanShellKey(List<ContextMenuEntry> entries, HashSet<string> seen,
        string subPath, string location, List<ScanIssue> failures, List<string> warnings,
        CancellationToken ct)
    {
        try
        {
            using var key = global::Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(subPath);
            if (key == null) return;

            foreach (var name in key.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var sub = key.OpenSubKey(name);
                    if (sub == null) continue;

                    var displayName = sub.GetValue(null)?.ToString() ?? name;
                    string command;
                    bool isOrphaned;

                    using var cmdKey = sub.OpenSubKey("command");
                    if (cmdKey != null)
                    {
                        command = cmdKey.GetValue(null)?.ToString() ?? "";
                        isOrphaned = !string.IsNullOrEmpty(command) &&
                                     !IsCoreVerb(subPath.Split('\\')[0], name) &&
                                     !CommandTargetExists(command);
                    }
                    else
                    {
                        // Shell-extension handler - the default value should be a CLSID.
                        var clsid = sub.GetValue(null)?.ToString() ?? "";
                        if (!clsid.StartsWith("{")) continue;
                        isOrphaned = !ClsidExists(clsid);
                        command = $"CLSID: {clsid}";
                    }

                    var regPath = $"{subPath}\\{name}";
                    if (!seen.Add(regPath)) continue;

                    entries.Add(new ContextMenuEntry
                    {
                        Name = displayName,
                        Command = command,
                        RegistryPath = regPath,
                        Location = location,
                        IsOrphaned = isOrphaned,
                        IsSelected = false,
                    });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    warnings.Add($"Context-menu entry '{subPath}\\{name}' could not be read: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            failures.Add(new ScanIssue($"context-menu:{subPath}", ex.Message, ex.GetType().Name));
        }
    }

    private static void ScanFileTypeShellEntries(List<ContextMenuEntry> entries, HashSet<string> seen,
        List<ScanIssue> failures, List<string> warnings, CancellationToken ct)
    {
        try
        {
            using var root = global::Microsoft.Win32.Registry.ClassesRoot;
            foreach (var name in root.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                if (!name.StartsWith('.')) continue;
                try
                {
                    using var extKey = root.OpenSubKey(name);
                    var progId = extKey?.GetValue(null)?.ToString();
                    if (string.IsNullOrEmpty(progId)) continue;

                    using var progKey = root.OpenSubKey($"{progId}\\shell");
                    if (progKey == null) continue;

                    foreach (var shellName in progKey.GetSubKeyNames())
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            using var shellSub = progKey.OpenSubKey(shellName);
                            using var cmdKey = shellSub?.OpenSubKey("command");
                            var cmd = cmdKey?.GetValue(null)?.ToString() ?? "";
                            if (string.IsNullOrEmpty(cmd)) continue;
                            if (IsCoreVerb(progId, shellName)) continue;

                            if (!IsCommandOrphaned(cmd)) continue; // Only show orphaned file-type verbs.

                            var regPath = $"{progId}\\shell\\{shellName}";
                            if (!seen.Add(regPath)) continue;

                            entries.Add(new ContextMenuEntry
                            {
                                Name = shellSub?.GetValue(null)?.ToString() ?? shellName,
                                Command = cmd,
                                RegistryPath = regPath,
                                Location = $"File Type ({name})",
                                IsOrphaned = true,
                                IsSelected = false,
                            });
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            warnings.Add($"File-type context-menu entry '{name}\\{shellName}' could not be read: {ex.Message}");
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    warnings.Add($"File-type context-menu extension '{name}' could not be read: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            failures.Add(new ScanIssue("context-menu:file-types", ex.Message, ex.GetType().Name));
        }
    }

    // ═══════════════════════════════════════════════════════
    //  Orphan detection
    // ═══════════════════════════════════════════════════════

    private static bool IsCommandOrphaned(string command) => !CommandTargetExists(command);

    /// <summary>
    /// Resolves a verb's command line the way Windows does: a quoted path,
    /// or an unquoted one tried at each space (shortest first), with ".exe"
    /// added when there's no extension and bare names looked up in the
    /// system folders, PATH and App Paths. A command whose program is the
    /// file itself (<c>"%1" %*</c>) always resolves.
    /// </summary>
    internal static bool CommandTargetExists(string command, Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        if (string.IsNullOrWhiteSpace(command)) return false;

        var text = command.Trim();
        string? quoted = null;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            quoted = end > 0 ? text[1..end] : text[1..];
        }

        var firstToken = quoted ?? text.Split(' ', 2)[0];
        if (firstToken.Length == 2 && firstToken[0] == '%' && "1lLvV".Contains(firstToken[1]))
            return true;

        var lowerToken = firstToken.ToLowerInvariant();
        foreach (var marker in SystemCommandMarkers)
            if (lowerToken.Contains(marker)) return true;

        if (quoted is not null)
            return Resolves(UserContext.Current.ExpandVariables(quoted), fileExists);

        var expanded = UserContext.Current.ExpandVariables(text);
        var start = 0;
        while (true)
        {
            var space = expanded.IndexOf(' ', start);
            var candidate = space < 0 ? expanded : expanded[..space];
            if (Resolves(candidate, fileExists)) return true;
            if (space < 0) return false;
            start = space + 1;
        }
    }

    private static bool Resolves(string path, Func<string, bool> fileExists)
    {
        path = path.Trim();
        if (path.Length == 0 || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;

        var names = Path.HasExtension(path) ? new[] { path } : new[] { path, path + ".exe" };
        foreach (var name in names)
        {
            if (Path.IsPathFullyQualified(name))
            {
                if (fileExists(name)) return true;
                continue;
            }
            if (name.Contains('\\') || name.Contains('/')) continue;

            foreach (var dir in SearchFolders())
            {
                try { if (fileExists(Path.Combine(dir, name))) return true; }
                catch (ArgumentException) { }
            }
            if (AppPathTarget(name) is { } registered && fileExists(registered)) return true;
        }
        return false;
    }

    private static IEnumerable<string> SearchFolders()
    {
        yield return Environment.SystemDirectory;
        yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var expanded = Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"'));
            if (Path.IsPathFullyQualified(expanded)) yield return expanded;
        }
    }

    private static string? AppPathTarget(string exeName)
    {
        const string appPaths = @"Software\Microsoft\Windows\CurrentVersion\App Paths\";
        foreach (var hive in new[] { global::Microsoft.Win32.Registry.LocalMachine, UserContext.Current.Hive })
        {
            try
            {
                using var key = hive.OpenSubKey(appPaths + exeName);
                var value = key?.GetValue(null)?.ToString()?.Trim().Trim('"');
                if (!string.IsNullOrEmpty(value)) return Environment.ExpandEnvironmentVariables(value);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    private static bool ClsidExists(string clsid)
    {
        try
        {
            var relative = $"CLSID\\{clsid}\\InprocServer32";
            using var key = global::Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(relative)
                         ?? global::Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($"WOW6432Node\\{relative}");
            if (key == null) return false;

            var dll = key.GetValue(null)?.ToString() ?? "";
            if (string.IsNullOrEmpty(dll)) return true; // Registered CLSID without path info — assume valid.
            return File.Exists(Environment.ExpandEnvironmentVariables(dll));
        }
        catch { return true; } // Err on safe side: treat ambiguous as valid.
    }

    // ═══════════════════════════════════════════════════════
    //  Helpers
    // ═══════════════════════════════════════════════════════

    private static string FriendlyLocation(string path) => path switch
    {
        @"*\shell" => "All Files",
        @"*\shellex\ContextMenuHandlers" => "All Files (Handlers)",
        @"Directory\shell" => "Folders",
        @"Directory\shellex\ContextMenuHandlers" => "Folders (Handlers)",
        @"Directory\Background\shell" => "Folder Background",
        @"Directory\Background\shellex\ContextMenuHandlers" => "Folder Background (Handlers)",
        @"Drive\shell" => "Drives",
        @"DesktopBackground\shell" => "Desktop",
        @"DesktopBackground\shellex\ContextMenuHandlers" => "Desktop (Handlers)",
        _ => path,
    };

}
