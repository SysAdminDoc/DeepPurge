using global::Microsoft.Win32;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Models;

namespace DeepPurge.Core.Registry;

/// <summary>
/// Cloud and storage clients add a folder to Explorer's navigation pane with
/// a <c>Desktop\NameSpace</c> CLSID whose server is shell32, and register a
/// sync root under <c>SyncRootManager</c>. The CLSID pass never sees either,
/// since neither points a COM server into the program's folder. This matches
/// them to one removed program by the icon it set or the folder it shows,
/// never by a missing target, which would also flag other clients and
/// folders on drives that aren't plugged in.
/// </summary>
internal static class NavigationPaneLeftovers
{
    private const string NameSpaceKey = @"Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace";
    private const string HideIconsKey = @"Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
    private const string SyncRootKey = @"Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";

    internal static List<LeftoverItem> Scan(
        AssociationHives hives,
        string installFolder,
        string programName,
        Func<string, bool>? volumeMounted = null)
    {
        var found = new List<LeftoverItem>();
        if (string.IsNullOrWhiteSpace(installFolder)) return found;
        volumeMounted ??= path => Path.GetPathRoot(path) is { Length: > 0 } root && Directory.Exists(root);

        var roots = new[]
        {
            (Software: hives.UserSoftware, Prefix: hives.UserSoftwarePrefix),
            (Software: hives.MachineSoftware, Prefix: hives.MachineSoftwarePrefix),
        };
        foreach (var (software, prefix) in roots)
        {
            using var nameSpace = Open(software, NameSpaceKey);
            foreach (var clsid in SubKeyNames(nameSpace))
            {
                if (!Guid.TryParse(clsid, out _)) continue;
                var (classes, classesPrefix) = FindClass(hives, clsid);
                using var classKey = Open(classes, $@"CLSID\{clsid}");
                if (classKey is null) continue;

                var target = ReadString(classKey, @"Instance\InitPropertyBag", "TargetFolderPath");
                if (target.Length > 0 && !volumeMounted(target)) continue;
                var icon = ReadString(classKey, "DefaultIcon", null);
                var byIcon = icon.Length > 0 && RegistryLeftoverScanner.ServiceBelongsTo(icon, installFolder);
                var byTarget = target.Length > 0 && RegistryLeftoverScanner.ServiceBelongsTo($"\"{target}\\x\"", installFolder);
                if (!byIcon && !byTarget) continue;

                var name = classKey.GetValue(null) as string ?? clsid;
                var why = byIcon ? $"its icon is {icon}" : $"it shows {target}";
                found.Add(Key($@"{prefix}\{NameSpaceKey}\{clsid}", $"Navigation pane entry {name}: {why}"));
                found.Add(Key($@"{classesPrefix}\CLSID\{clsid}", $"Navigation pane folder {name}"));
                using var hidden = Open(hives.UserSoftware, HideIconsKey);
                if (hidden?.GetValue(clsid) is not null)
                    found.Add(Value($@"{hives.UserSoftwarePrefix}\{HideIconsKey}", clsid, $"Desktop icon setting for {name}"));
            }
        }

        using var syncRoots = Open(hives.MachineSoftware, SyncRootKey);
        foreach (var id in SubKeyNames(syncRoots))
        {
            using var entry = Open(syncRoots, id);
            var provider = id.Split('!')[0];
            var icon = entry?.GetValue("IconResource") as string ?? "";
            var byIcon = icon.Length > 0 && RegistryLeftoverScanner.ServiceBelongsTo(icon, installFolder);
            if (!byIcon && !NamesProvider(programName, provider)) continue;
            var item = Key($@"{hives.MachineSoftwarePrefix}\{SyncRootKey}\{id}",
                byIcon ? $"Cloud sync root for {provider}: its icon is {icon}" : $"Cloud sync root named {provider}");
            if (!byIcon) item.Confidence = LeftoverConfidence.Risky;
            found.Add(item);
        }
        return found;
    }

    /// <summary>
    /// A sync root's provider name (the part before the first '!') is the
    /// program's when it's a whole word of the program's name, so "Box"
    /// doesn't claim Dropbox's root.
    /// </summary>
    private static bool NamesProvider(string programName, string provider)
        => provider.Length >= 3 && !string.IsNullOrWhiteSpace(programName) &&
           Regex.IsMatch(programName, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(provider)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);

    /// <summary>The user's copy of a CLSID hides the machine's, as in the merged view.</summary>
    private static (RegistryKey? Classes, string Prefix) FindClass(AssociationHives hives, string clsid)
    {
        using (var user = Open(hives.UserClasses, $@"CLSID\{clsid}"))
            if (user is not null) return (hives.UserClasses, hives.UserClassesPrefix);
        return (hives.MachineClasses, hives.MachineClassesPrefix);
    }

    private static string ReadString(RegistryKey key, string subKey, string? value)
    {
        using var k = Open(key, subKey);
        return k?.GetValue(value) as string ?? "";
    }

    private static IEnumerable<string> SubKeyNames(RegistryKey? key)
    {
        if (key is null) return Array.Empty<string>();
        try { return key.GetSubKeyNames(); }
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
}
