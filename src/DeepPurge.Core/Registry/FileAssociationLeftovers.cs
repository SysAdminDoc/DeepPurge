using global::Microsoft.Win32;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Models;

namespace DeepPurge.Core.Registry;

/// <summary>
/// The four registry roots association leftovers live in, each opened on its
/// own so a hit names the physical copy it came from. <c>HKCR</c> is a merged
/// view: a row that says <c>HKCR\X</c> makes cleanup remove the user's copy and
/// the machine's, even when only one of them belongs to the removed program.
/// </summary>
internal sealed record AssociationHives(
    RegistryKey? UserSoftware, string UserSoftwarePrefix,
    RegistryKey? UserClasses, string UserClassesPrefix,
    RegistryKey? MachineSoftware, string MachineSoftwarePrefix,
    RegistryKey? MachineClasses, string MachineClassesPrefix) : IDisposable
{
    internal static AssociationHives OpenForDesktopUser()
    {
        var user = App.UserContext.Current;
        RegistryKey? userClasses;
        string userClassesPrefix;
        if (!string.IsNullOrEmpty(user.Sid))
        {
            userClasses = global::Microsoft.Win32.Registry.Users.OpenSubKey($"{user.Sid}_Classes");
            userClassesPrefix = $@"HKU\{user.Sid}_Classes";
        }
        else
        {
            userClasses = user.Hive.OpenSubKey(@"Software\Classes");
            userClassesPrefix = @"HKCU\Software\Classes";
        }
        return new AssociationHives(
            user.Hive.OpenSubKey("Software"), @"HKCU\Software",
            userClasses, userClassesPrefix,
            global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey("SOFTWARE"), @"HKLM\SOFTWARE",
            global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes"), @"HKLM\SOFTWARE\Classes");
    }

    public void Dispose()
    {
        UserSoftware?.Dispose();
        UserClasses?.Dispose();
        MachineSoftware?.Dispose();
        MachineClasses?.Dispose();
    }
}

/// <summary>
/// Finds what an uninstaller leaves behind in file associations: the ProgID,
/// <c>Applications\&lt;exe&gt;</c>, the <c>OpenWithProgids</c> and Explorer
/// <c>FileExts</c> Open With values, and <c>RegisteredApplications</c>. Each
/// hit carries the exact hive, key and value, so cleanup never falls through
/// to another program's working copy with the same name.
/// </summary>
internal static class FileAssociationLeftovers
{
    private const string FileExtsKey = @"Microsoft\Windows\CurrentVersion\Explorer\FileExts";
    private const int MaxClassesEnumerated = 20_000;

    /// <summary>Executable names too common to tie an Open With entry to one program.</summary>
    private static readonly HashSet<string> GenericExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup.exe", "install.exe", "installer.exe", "uninstall.exe", "uninst.exe", "unins000.exe",
        "update.exe", "updater.exe", "launcher.exe", "app.exe", "main.exe", "run.exe", "start.exe",
        "helper.exe", "service.exe", "client.exe",
    };

    internal static List<LeftoverItem> Scan(
        AssociationHives hives,
        string installFolder,
        IEnumerable<string>? knownExePaths = null)
    {
        var results = new List<LeftoverItem>();
        if (string.IsNullOrWhiteSpace(installFolder)) return results;

        var user = new ClassesRoot(hives.UserClasses, hives.UserClassesPrefix);
        var machine = new ClassesRoot(hives.MachineClasses, hives.MachineClassesPrefix);

        // Applications\<exe> keys that run from the removed folder, and the
        // executable names another Applications key says run from elsewhere.
        var ownedExeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var foreignExeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { user, machine })
        {
            using var applications = root.Key?.OpenSubKey("Applications");
            if (applications is null) continue;
            foreach (var exe in SafeSubKeyNames(applications))
            {
                using var appKey = Open(applications, exe);
                var command = FirstShellCommand(appKey);
                if (command.Length == 0) continue;
                if (RunsFrom(command, installFolder))
                {
                    ownedExeNames.Add(exe);
                    results.Add(Key(
                        $@"{root.Prefix}\Applications\{exe}",
                        $"Open With registration for {exe}: {command}"));
                }
                else
                {
                    foreignExeNames.Add(exe);
                }
            }
        }
        foreach (var path in knownExePaths ?? Enumerable.Empty<string>())
        {
            var exe = Path.GetFileName(Execution.CommandImage.ExecutableOf(path));
            if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && RunsFrom(path, installFolder))
                ownedExeNames.Add(exe);
        }
        ownedExeNames.RemoveWhere(e => GenericExeNames.Contains(e) || foreignExeNames.Contains(e));

        // Every ProgID an extension names, in either classes root or in the
        // user's Explorer FileExts, is checked in each root on its own.
        var extensions = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { user, machine })
        {
            foreach (var ext in ExtensionNames(root.Key))
            {
                extensions.Add(ext);
                using var extKey = Open(root.Key, ext);
                if (extKey?.GetValue(null) is string progId && progId.Length > 0) candidates.Add(progId);
                using var withProgIds = extKey?.OpenSubKey("OpenWithProgids");
                foreach (var name in SafeValueNames(withProgIds)) if (name.Length > 0) candidates.Add(name);
            }
        }
        using var fileExts = hives.UserSoftware?.OpenSubKey(FileExtsKey);
        var userExtensions = ExtensionNames(fileExts).ToList();
        foreach (var ext in userExtensions)
        {
            using var withProgIds = Open(fileExts, $@"{ext}\OpenWithProgids");
            foreach (var name in SafeValueNames(withProgIds)) if (name.Length > 0) candidates.Add(name);
        }

        // A name with a backslash would open a deeper key, not a ProgID.
        candidates.RemoveWhere(c => c.Contains('\\'));
        foreach (var progId in candidates)
        {
            foreach (var root in new[] { user, machine })
            {
                var command = root.CommandOf(progId);
                if (command.Length == 0 || !RunsFrom(command, installFolder)) continue;
                root.Owned.Add(progId);
                results.Add(Key(
                    $@"{root.Prefix}\{progId}",
                    $"File type {progId}: {command}"));
            }
        }

        // A value names a ProgID without saying which copy. It belongs to the
        // removed program when the copy Windows would use for it does: the
        // user's first, then the machine's, for the user's own values, and
        // the machine's for the machine's values, which every account sees.
        bool UserSeesOwned(string progId)
            => user.Exists(progId) ? user.Owned.Contains(progId) : machine.Owned.Contains(progId);

        var valueRoots = new (ClassesRoot Root, Func<string, bool> SeesOwned)[]
        {
            (user, UserSeesOwned),
            (machine, machine.Owned.Contains),
        };
        foreach (var (root, seesOwned) in valueRoots)
        {
            foreach (var ext in extensions)
            {
                using var withProgIds = Open(root.Key, $@"{ext}\OpenWithProgids");
                foreach (var name in SafeValueNames(withProgIds))
                {
                    if (name.Length == 0 || !seesOwned(name)) continue;
                    results.Add(Value(
                        $@"{root.Prefix}\{ext}\OpenWithProgids", name,
                        $"{ext} lists {name} in Open With"));
                }
            }
        }

        var fileExtsPrefix = $@"{hives.UserSoftwarePrefix}\{FileExtsKey}";
        foreach (var ext in userExtensions)
        {
            using var withProgIds = Open(fileExts, $@"{ext}\OpenWithProgids");
            foreach (var name in SafeValueNames(withProgIds))
            {
                if (name.Length == 0 || !UserSeesOwned(name)) continue;
                results.Add(Value(
                    $@"{fileExtsPrefix}\{ext}\OpenWithProgids", name,
                    $"Explorer's Open With list for {ext} names {name}"));
            }

            using var withList = Open(fileExts, $@"{ext}\OpenWithList");
            foreach (var name in SafeValueNames(withList))
            {
                if (name.Length == 0 || name.Equals("MRUList", StringComparison.OrdinalIgnoreCase)) continue;
                if (withList!.GetValue(name) is not string exe || !ownedExeNames.Contains(exe)) continue;
                results.Add(Value(
                    $@"{fileExtsPrefix}\{ext}\OpenWithList", name,
                    $"Explorer's Open With list for {ext} names {exe}"));
            }
        }

        AddRegisteredApplications(hives.UserSoftware, hives.UserSoftwarePrefix, installFolder, user, machine, results);
        AddRegisteredApplications(hives.MachineSoftware, hives.MachineSoftwarePrefix, installFolder, machine, machine, results);
        return results;
    }

    /// <summary>
    /// <c>RegisteredApplications</c> maps a name to a Capabilities key in the
    /// same hive. The value belongs to the removed program when that key's
    /// icon runs from the removed folder, or its file associations name a
    /// ProgID that does.
    /// </summary>
    private static void AddRegisteredApplications(
        RegistryKey? software,
        string prefix,
        string installFolder,
        ClassesRoot primary,
        ClassesRoot fallback,
        List<LeftoverItem> results)
    {
        using var registered = software?.OpenSubKey("RegisteredApplications");
        foreach (var name in SafeValueNames(registered))
        {
            if (name.Length == 0 || registered!.GetValue(name) is not string capabilitiesPath) continue;
            var relative = capabilitiesPath.Trim().TrimStart('\\');
            if (relative.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase))
                relative = relative[@"Software\".Length..];
            using var capabilities = Open(software, relative);
            if (capabilities is null) continue;

            var icon = capabilities.GetValue("ApplicationIcon") as string ?? string.Empty;
            var owned = icon.Length > 0 && RunsFrom(icon.Split(',')[0], installFolder);
            if (!owned)
            {
                using var associations = capabilities.OpenSubKey("FileAssociations");
                owned = SafeValueNames(associations).Any(ext =>
                    associations!.GetValue(ext) is string progId &&
                    (primary.Exists(progId) ? primary.Owned.Contains(progId) : fallback.Owned.Contains(progId)));
            }
            if (!owned) continue;
            results.Add(Value(
                $@"{prefix}\RegisteredApplications", name,
                $"Default Apps registration {name} -> {capabilitiesPath}"));
        }
    }

    private static bool RunsFrom(string command, string installFolder)
        => RegistryLeftoverScanner.ServiceBelongsTo(command, installFolder);

    private static string FirstShellCommand(RegistryKey? key)
    {
        using var shell = key?.OpenSubKey("shell");
        if (shell is null) return string.Empty;
        var verbs = SafeSubKeyNames(shell).ToList();
        var preferred = shell.GetValue(null) as string;
        foreach (var verb in new[] { preferred, "open" }.Concat(verbs))
        {
            if (string.IsNullOrEmpty(verb)) continue;
            using var command = Open(shell, $@"{verb}\command");
            if (command?.GetValue(null) is string text && text.Length > 0) return text;
        }
        return string.Empty;
    }

    private static IEnumerable<string> ExtensionNames(RegistryKey? root)
        => SafeSubKeyNames(root).Take(MaxClassesEnumerated)
            .Where(n => n.Length > 1 && n[0] == '.');

    private static IEnumerable<string> SafeSubKeyNames(RegistryKey? key)
    {
        if (key is null) return Array.Empty<string>();
        try { return key.GetSubKeyNames(); }
        catch (Exception ex) { Log.Warn($"Registry scan: {key.Name}: {ex.Message}"); return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeValueNames(RegistryKey? key)
    {
        if (key is null) return Array.Empty<string>();
        try { return key.GetValueNames(); }
        catch (Exception ex) { Log.Warn($"Registry scan: {key.Name}: {ex.Message}"); return Array.Empty<string>(); }
    }

    private static RegistryKey? Open(RegistryKey? parent, string subKey)
    {
        if (parent is null) return null;
        try { return parent.OpenSubKey(subKey); }
        catch (Exception ex) { Log.Warn($"Registry scan: {parent.Name}\\{subKey}: {ex.Message}"); return null; }
    }

    private static LeftoverItem Key(string path, string details) => new()
    {
        Path = path,
        DisplayPath = path,
        Type = LeftoverType.RegistryKey,
        Confidence = LeftoverConfidence.Moderate,
        IsSelected = false,
        Details = details,
    };

    private static LeftoverItem Value(string keyPath, string valueName, string details) => new()
    {
        Path = $@"{keyPath}\{valueName}",
        DisplayPath = $@"{keyPath} -> {valueName}",
        RegistryKeyPath = keyPath,
        RegistryValueName = valueName,
        Type = LeftoverType.RegistryValue,
        Confidence = LeftoverConfidence.Moderate,
        IsSelected = false,
        Details = details,
    };

    private sealed class ClassesRoot(RegistryKey? key, string prefix)
    {
        private readonly Dictionary<string, string> _commands = new(StringComparer.OrdinalIgnoreCase);

        internal RegistryKey? Key { get; } = key;
        internal string Prefix { get; } = prefix;
        internal HashSet<string> Owned { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal bool Exists(string progId)
        {
            using var k = Open(Key, progId);
            return k is not null;
        }

        internal string CommandOf(string progId)
        {
            if (_commands.TryGetValue(progId, out var cached)) return cached;
            using var k = Open(Key, progId);
            return _commands[progId] = FirstShellCommand(k);
        }
    }
}
