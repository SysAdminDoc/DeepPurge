using DeepPurge.Core.App;
using global::Microsoft.Win32;
using DeepPurge.Core.Data;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Models;

namespace DeepPurge.Core.Registry;

public class RegistryLeftoverScanner
{
    private readonly HashSet<string> _exclusions;
    private readonly List<string> _searchTerms = new();
    private string? _publisherTerm;
    private readonly List<InstalledProgram> _otherInstalledPrograms = new();

    private const string MuiCacheKey =
        @"HKCU\SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";

    // System-critical keys that must NEVER be deleted
    private static readonly HashSet<string> SystemProtectedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        @"HKLM\SOFTWARE\Microsoft\Windows",
        @"HKLM\SOFTWARE\Microsoft\Windows NT",
        @"HKLM\SOFTWARE\Classes",
        @"HKLM\SYSTEM\CurrentControlSet",
        @"HKLM\SOFTWARE\Policies",
        @"HKCU\SOFTWARE\Microsoft\Windows",
        @"HKCU\SOFTWARE\Policies",
    };

    // Common shared component publishers to be cautious with
    private static readonly HashSet<string> SharedPublishers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Microsoft Corporation", "Intel", "Intel Corporation",
        "NVIDIA", "NVIDIA Corporation", "AMD", "Advanced Micro Devices",
        "Realtek", "Qualcomm", "Broadcom", "Google", "Google LLC",
        "Apple", "Apple Inc.", "Oracle", "Oracle Corporation",
    };

    // Words too generic for standalone registry key matching
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop", "windows", "system", "program", "programs",
        "application", "software", "portable", "update", "updater",
        "service", "driver", "runtime", "framework", "module",
        "app", "tool", "tools", "utility", "free", "pro", "plus",
        "setup", "install", "installer", "uninstall", "launcher",
        "manager", "editor", "viewer", "player", "reader", "client",
        "server", "host", "helper", "agent", "studio", "suite",
        "version", "edition", "release", "build", "x86", "x64",
        "data", "files", "temp", "cache", "config", "settings",
        "the", "for", "and", "net", "new", "web", "all",
    };

    public RegistryLeftoverScanner(HashSet<string>? customExclusions = null)
    {
        _exclusions = customExclusions ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public List<LeftoverItem> ScanForLeftovers(InstalledProgram program, ScanMode mode)
    {
        var leftovers = new List<LeftoverItem>();
        BuildOwnershipReference(program);

        var sigMatch = LeftoverSignatureDb.FindMatch(program.DisplayName);
        if (sigMatch != null)
        {
            foreach (var regPath in sigMatch.RegistryPaths)
            {
                if (!Safety.SafetyGuard.IsRegistryPathSafeToDelete(regPath)) continue;
                if (!RegistryKeyExists(regPath)) continue;
                leftovers.Add(new LeftoverItem
                {
                    Path = regPath, DisplayPath = regPath,
                    Type = LeftoverType.RegistryKey,
                    Confidence = LeftoverConfidence.Safe,
                    IsSelected = true, Details = "Known leftover (signature match)"
                });
            }
        }

        BuildSearchTerms(program);

        // 1. Remove the uninstall registry key itself
        ScanUninstallKey(program, leftovers);

        // 2. Scan application-specific software keys
        ScanSoftwareKeys(leftovers, mode);

        // 3. Scan COM/ActiveX registrations
        if (mode >= ScanMode.Moderate)
            ScanComRegistrations(program, leftovers);

        // 4. Scan App Paths
        ScanAppPaths(program, leftovers);

        // 5. Scan file associations, and the tray icon settings Windows keeps per program
        if (mode >= ScanMode.Moderate)
        {
            ScanFileAssociations(program, leftovers);
            ScanNotifyIconSettings(program, leftovers);
        }

        // 6. Scan startup entries
        ScanStartupEntries(leftovers);

        // 7. Scan services
        if (mode >= ScanMode.Moderate)
            ScanServices(program, leftovers);

        // 8. Scan firewall rules
        if (mode >= ScanMode.Advanced)
            ScanFirewallRules(program, leftovers);

        // 9. Scan MUI cache
        if (mode >= ScanMode.Moderate)
            ScanMuiCache(program, leftovers);

        // 10. Scan shell extensions
        if (mode >= ScanMode.Advanced)
            ScanShellExtensions(program, leftovers);

        // 11. Scan AppCompat flags
        if (mode >= ScanMode.Advanced)
            ScanAppCompatFlags(program, leftovers);

        // 12. Scan MSI installer data
        if (program.IsWindowsInstaller)
            ScanMsiData(program, leftovers);

        ApplyOwnershipGates(program, leftovers);
        return leftovers;
    }

    private void BuildOwnershipReference(InstalledProgram targetProgram)
    {
        _otherInstalledPrograms.Clear();
        try
        {
            foreach (var installed in InstalledProgramScanner.GetAllInstalledPrograms())
            {
                if (installed.RegistryPath.Equals(
                        targetProgram.RegistryPath,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                _otherInstalledPrograms.Add(installed);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Failed to build registry ownership reference: {ex.Message}");
        }
    }

    private void ApplyOwnershipGates(
        InstalledProgram targetProgram,
        List<LeftoverItem> leftovers)
    {
        foreach (var item in leftovers)
        {
            var decision = LeftoverOwnershipGate.Evaluate(
                targetProgram,
                item.Path,
                _otherInstalledPrograms,
                BuildEvidence(item));
            var publisherConflicts = FindSharedPublisherConflicts(
                item.Path,
                targetProgram,
                _publisherTerm,
                _searchTerms,
                _otherInstalledPrograms);
            item.Evidence = decision.Evidence.ToList();
            item.OwnershipConflicts = decision.Conflicts.Concat(publisherConflicts).ToList();
            item.IsAutoRemovalEligible = decision.AutoRemovalEligible && publisherConflicts.Count == 0;

            if (item.IsAutoRemovalEligible) continue;

            var reviewReason = publisherConflicts.Count > 0
                ? publisherConflicts[0].Reason
                : decision.ReviewReason;
            item.IsSelected = false;
            item.Confidence = decision.ProtectedBySystem || item.OwnershipConflicts.Count > 0
                ? LeftoverConfidence.Risky
                : item.Confidence == LeftoverConfidence.Safe
                    ? LeftoverConfidence.Moderate
                    : item.Confidence;
            item.Details = string.IsNullOrWhiteSpace(reviewReason)
                ? item.Details
                : $"{item.Details}; review-only: {reviewReason}";
        }
    }

    private IEnumerable<LeftoverEvidence> BuildEvidence(LeftoverItem item)
    {
        var evidence = new List<LeftoverEvidence>();
        if (item.Details.Contains("signature match", StringComparison.OrdinalIgnoreCase))
            evidence.Add(new LeftoverEvidence("Signature", item.Details, EvidenceStrength.Strong));
        if (item.Details.Contains("uninstall registry", StringComparison.OrdinalIgnoreCase))
            evidence.Add(new LeftoverEvidence("UninstallIdentity", item.Path, EvidenceStrength.Strong));

        var name = Path.GetFileName(item.Path);
        var confidence = ClassifyConfidence(item.Path);
        if (confidence == LeftoverConfidence.Safe)
            evidence.Add(new LeftoverEvidence("RegistryIdentity", name, EvidenceStrength.Strong));
        else if (confidence == LeftoverConfidence.Moderate)
            evidence.Add(new LeftoverEvidence("RegistryName", name, EvidenceStrength.Supporting));

        if (item.Details.Contains("startup", StringComparison.OrdinalIgnoreCase) ||
            item.Details.Contains("registration", StringComparison.OrdinalIgnoreCase) ||
            item.Details.Contains("cache", StringComparison.OrdinalIgnoreCase))
        {
            evidence.Add(new LeftoverEvidence("ScannerContext", item.Details, EvidenceStrength.Supporting));
        }

        if (evidence.Count == 0)
            evidence.Add(new LeftoverEvidence("Scanner", item.Details, EvidenceStrength.Weak));
        return evidence;
    }

    private void BuildSearchTerms(InstalledProgram program)
    {
        var (terms, publisherTerm) = BuildSearchTermsFor(program);
        _searchTerms.Clear();
        _searchTerms.AddRange(terms);
        _publisherTerm = publisherTerm;
    }

    /// <summary>
    /// The names a leftover may carry. The publisher is returned separately:
    /// a key named after the publisher can belong to every product it makes.
    /// </summary>
    internal static (List<string> Terms, string? PublisherTerm) BuildSearchTermsFor(InstalledProgram program)
    {
        var terms = new List<string>();
        string? publisherTerm = null;

        if (!string.IsNullOrEmpty(program.DisplayName))
            terms.Add(program.DisplayName);

        if (!string.IsNullOrEmpty(program.Publisher) && !SharedPublishers.Contains(program.Publisher)
            && !StopWords.Contains(program.Publisher) && program.Publisher.Length > 2)
        {
            terms.Add(program.Publisher);
            publisherTerm = program.Publisher;
        }

        if (!string.IsNullOrEmpty(program.RegistryKeyName) && program.RegistryKeyName.Length > 3
            && !program.RegistryKeyName.StartsWith('{') && !StopWords.Contains(program.RegistryKeyName))
            terms.Add(program.RegistryKeyName);

        // Extract exe name from uninstall string
        var exeName = ExtractExeName(program.UninstallString);
        if (!string.IsNullOrEmpty(exeName) && exeName.Length > 3)
        {
            var nameWithoutExt = Path.GetFileNameWithoutExtension(exeName);
            if (!string.IsNullOrEmpty(nameWithoutExt) && nameWithoutExt.Length > 3 && !StopWords.Contains(nameWithoutExt))
                terms.Add(nameWithoutExt);
        }

        // Extract folder name from install location
        if (!string.IsNullOrEmpty(program.InstallLocation))
        {
            var folderName = Path.GetFileName(program.InstallLocation.TrimEnd('\\'));
            if (!string.IsNullOrEmpty(folderName) && folderName.Length > 2 && !StopWords.Contains(folderName))
                terms.Add(folderName);
        }

        // Remove remaining generic terms
        terms.RemoveAll(t => t.Length <= 2 || StopWords.Contains(t));
        if (publisherTerm != null && !terms.Contains(publisherTerm)) publisherTerm = null;
        return (terms, publisherTerm);
    }

    private bool MatchesProgram(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return _searchTerms.Any(term =>
            text.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private LeftoverConfidence ClassifyConfidence(string keyPath)
        => ClassifyRegistryConfidence(keyPath, _searchTerms, _publisherTerm, _exclusions);

    internal static LeftoverConfidence ClassifyRegistryConfidence(
        string keyPath,
        IReadOnlyCollection<string> terms,
        string? publisherTerm,
        ISet<string> exclusions)
    {
        if (exclusions.Contains(keyPath)) return LeftoverConfidence.Risky;
        if (SystemProtectedKeys.Any(sp => keyPath.StartsWith(sp, StringComparison.OrdinalIgnoreCase)))
            return LeftoverConfidence.Risky;

        // High confidence only when the key is named after the product
        // itself. A key named after the publisher is shared by everything
        // that publisher makes, so it is at most supporting evidence.
        if (terms.Any(t => !IsPublisher(t, publisherTerm) &&
                           keyPath.EndsWith($@"\{t}", StringComparison.OrdinalIgnoreCase)))
            return LeftoverConfidence.Safe;

        return LeftoverConfidence.Moderate;
    }

    /// <summary>
    /// When a key matched only through the publisher's name, every other
    /// installed program from that publisher may own it. Each one becomes an
    /// ownership conflict, which keeps the key unticked and review-only.
    /// </summary>
    internal static IReadOnlyList<OwnershipConflict> FindSharedPublisherConflicts(
        string itemPath,
        InstalledProgram target,
        string? publisherTerm,
        IReadOnlyCollection<string> terms,
        IEnumerable<InstalledProgram> others)
    {
        if (string.IsNullOrEmpty(publisherTerm) || string.IsNullOrEmpty(itemPath))
            return Array.Empty<OwnershipConflict>();

        var leaf = itemPath.TrimEnd('\\');
        var slash = leaf.LastIndexOf('\\');
        if (slash >= 0) leaf = leaf[(slash + 1)..];
        if (!leaf.Contains(publisherTerm, StringComparison.OrdinalIgnoreCase))
            return Array.Empty<OwnershipConflict>();
        if (terms.Any(t => !IsPublisher(t, publisherTerm) &&
                           leaf.Contains(t, StringComparison.OrdinalIgnoreCase)))
            return Array.Empty<OwnershipConflict>();

        return others
            .Where(o => o.Publisher.Equals(target.Publisher, StringComparison.OrdinalIgnoreCase) &&
                        !o.DisplayName.Equals(target.DisplayName, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(o.DisplayName))
            .GroupBy(o => o.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Select(o => new OwnershipConflict(
                o.DisplayName,
                string.IsNullOrEmpty(o.RegistryPath) ? o.DisplayName : o.RegistryPath,
                itemPath,
                $"{publisherTerm} also publishes {o.DisplayName}, which is still installed"))
            .ToList();
    }

    private static bool IsPublisher(string term, string? publisherTerm)
        => publisherTerm != null && term.Equals(publisherTerm, StringComparison.OrdinalIgnoreCase);

    // --- Individual scan methods ---

    private void ScanUninstallKey(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        var fullPath = program.RegistryPath;
        if (!string.IsNullOrEmpty(fullPath))
        {
            leftovers.Add(new LeftoverItem
            {
                Path = fullPath,
                DisplayPath = fullPath,
                Type = LeftoverType.RegistryKey,
                Confidence = LeftoverConfidence.Safe,
                IsSelected = true,
                Details = "Uninstall registry entry"
            });
        }
    }

    private void ScanSoftwareKeys(List<LeftoverItem> leftovers, ScanMode mode)
    {
        // Search HKLM\SOFTWARE and HKCU\SOFTWARE for keys matching the program
        var roots = new (RegistryKey Hive, string Prefix, string[] Paths)[]
        {
            (global::Microsoft.Win32.Registry.LocalMachine, "HKLM", new[] { "SOFTWARE", @"SOFTWARE\WOW6432Node" }),
            (UserContext.Current.Hive, "HKCU", new[] { "SOFTWARE" }),
        };

        foreach (var (hive, prefix, paths) in roots)
        {
            foreach (var basePath in paths)
            {
                try
                {
                    using var softwareKey = hive.OpenSubKey(basePath);
                    if (softwareKey == null) continue;

                    foreach (var subName in softwareKey.GetSubKeyNames())
                    {
                        if (MatchesProgram(subName))
                        {
                            // Skip the main Microsoft/Windows keys
                            if (subName.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals("Classes", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals("Policies", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var fullPath = $@"{prefix}\{basePath}\{subName}";
                            var confidence = ClassifyConfidence(fullPath);

                            leftovers.Add(new LeftoverItem
                            {
                                Path = fullPath,
                                DisplayPath = fullPath,
                                Type = LeftoverType.RegistryKey,
                                Confidence = confidence,
                                IsSelected = confidence == LeftoverConfidence.Safe,
                                Details = "Application settings key"
                            });
                        }

                        // Second level: check Publisher\AppName pattern
                        if (mode >= ScanMode.Moderate)
                        {
                            try
                            {
                                using var pubKey = softwareKey.OpenSubKey(subName);
                                if (pubKey == null) continue;

                                foreach (var appName in pubKey.GetSubKeyNames())
                                {
                                    if (MatchesProgram(appName))
                                    {
                                        var fullPath = $@"{prefix}\{basePath}\{subName}\{appName}";
                                        var confidence = ClassifyConfidence(fullPath);
                                        leftovers.Add(new LeftoverItem
                                        {
                                            Path = fullPath,
                                            DisplayPath = fullPath,
                                            Type = LeftoverType.RegistryKey,
                                            Confidence = confidence,
                                            IsSelected = confidence == LeftoverConfidence.Safe,
                                            Details = $"Application key under {subName}"
                                        });
                                    }
                                }
                            }
                            catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
                        }
                    }
                }
                catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
            }
        }
    }

    private void ScanComRegistrations(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        if (string.IsNullOrEmpty(program.InstallLocation)) return;
        var installPath = program.InstallLocation.ToLowerInvariant();

        try
        {
            using var clsidKey = global::Microsoft.Win32.Registry.ClassesRoot.OpenSubKey("CLSID");
            if (clsidKey == null) return;

            foreach (var guid in clsidKey.GetSubKeyNames())
            {
                try
                {
                    using var entry = clsidKey.OpenSubKey($@"{guid}\InprocServer32");
                    var dllPath = entry?.GetValue(null) as string ?? "";
                    if (!string.IsNullOrEmpty(dllPath) && dllPath.ToLowerInvariant().Contains(installPath))
                    {
                        leftovers.Add(new LeftoverItem
                        {
                            Path = $@"HKCR\CLSID\{guid}",
                            DisplayPath = $@"HKCR\CLSID\{guid}",
                            Type = LeftoverType.RegistryKey,
                            Confidence = LeftoverConfidence.Moderate,
                            IsSelected = false,
                            Details = $"COM registration pointing to: {dllPath}"
                        });
                    }

                    using var localServer = clsidKey.OpenSubKey($@"{guid}\LocalServer32");
                    var exePath = localServer?.GetValue(null) as string ?? "";
                    if (!string.IsNullOrEmpty(exePath) && exePath.ToLowerInvariant().Contains(installPath))
                    {
                        leftovers.Add(new LeftoverItem
                        {
                            Path = $@"HKCR\CLSID\{guid}",
                            DisplayPath = $@"HKCR\CLSID\{guid}",
                            Type = LeftoverType.RegistryKey,
                            Confidence = LeftoverConfidence.Moderate,
                            IsSelected = false,
                            Details = $"COM server pointing to: {exePath}"
                        });
                    }
                }
                catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
    }

    private void ScanAppPaths(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        var paths = new[] {
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", global::Microsoft.Win32.Registry.LocalMachine, "HKLM"),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", UserContext.Current.Hive, "HKCU"),
        };

        foreach (var (regPath, hive, prefix) in paths)
        {
            try
            {
                using var appPathsKey = hive.OpenSubKey(regPath);
                if (appPathsKey == null) continue;

                foreach (var exeName in appPathsKey.GetSubKeyNames())
                {
                    if (MatchesProgram(Path.GetFileNameWithoutExtension(exeName)))
                    {
                        var fullPath = $@"{prefix}\{regPath}\{exeName}";
                        leftovers.Add(new LeftoverItem
                        {
                            Path = fullPath,
                            DisplayPath = fullPath,
                            Type = LeftoverType.RegistryKey,
                            Confidence = LeftoverConfidence.Safe,
                            IsSelected = true,
                            Details = "App Paths registration"
                        });
                    }
                }
            }
            catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
        }
    }

    private void ScanFileAssociations(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        if (string.IsNullOrEmpty(program.InstallLocation)) return;

        try
        {
            using var hives = AssociationHives.OpenForDesktopUser();
            leftovers.AddRange(FileAssociationLeftovers.Scan(
                hives, program.InstallLocation, ProgramExecutables(program)));
            leftovers.AddRange(NavigationPaneLeftovers.Scan(hives, program.InstallLocation, program.DisplayName));
        }
        catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
    }

    private const string NotifyIconSettingsKey = @"Control Panel\NotifyIconSettings";

    private static void ScanNotifyIconSettings(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        if (string.IsNullOrEmpty(program.InstallLocation)) return;
        try
        {
            using var root = UserContext.Current.Hive.OpenSubKey(NotifyIconSettingsKey);
            leftovers.AddRange(NotifyIconLeftovers(root, $@"HKCU\{NotifyIconSettingsKey}", program.InstallLocation));
        }
        catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
    }

    /// <summary>
    /// Windows 11 keeps one key per tray icon under <c>NotifyIconSettings</c>,
    /// with the program's path in <c>ExecutablePath</c>, often written as a
    /// known-folder GUID plus the rest of the path. A key whose program ran
    /// from the removed folder is a leftover.
    /// </summary>
    internal static List<LeftoverItem> NotifyIconLeftovers(RegistryKey? root, string prefix, string installFolder)
    {
        var found = new List<LeftoverItem>();
        if (root is null) return found;
        foreach (var id in root.GetSubKeyNames())
        {
            try
            {
                using var entry = root.OpenSubKey(id);
                if (entry?.GetValue("ExecutablePath") is not string stored || stored.Length == 0) continue;
                var executable = ResolveKnownFolderPrefix(stored);
                if (!ServiceBelongsTo($"\"{executable}\"", installFolder)) continue;
                found.Add(new LeftoverItem
                {
                    Path = $@"{prefix}\{id}",
                    DisplayPath = $@"{prefix}\{id} ({Path.GetFileName(executable)})",
                    Type = LeftoverType.RegistryKey,
                    Confidence = LeftoverConfidence.Moderate,
                    IsSelected = false,
                    Details = $"Tray icon settings for {executable}",
                });
            }
            catch (Exception ex) { Log.Warn($"Registry scan: {prefix}\\{id}: {ex.Message}"); }
        }
        return found;
    }

    /// <summary>
    /// Turns <c>{GUID}\rest</c> into a real path. The per-user folders come
    /// from the desktop user's profile, since an elevated process would get
    /// its own account's folders from the shell.
    /// </summary>
    internal static string ResolveKnownFolderPrefix(string path)
    {
        if (path.Length < 38 || path[0] != '{' || path[37] != '}' || !Guid.TryParse(path[..38], out var id))
            return path;
        var rest = path[38..];
        var user = UserContext.Current;
        var perUser = id.ToString("D").ToUpperInvariant() switch
        {
            "F1B32785-6FBA-4FCF-9D55-7B8E7F157091" => user.LocalAppData,
            "3EB685DB-65F9-4CF6-A03A-E3EF65729F3D" => user.RoamingAppData,
            "5CD7AEE2-2219-4A67-B85D-6C9CE15660CB" => Path.Combine(user.LocalAppData, "Programs"),
            _ => null,
        };
        if (perUser is not null) return perUser + rest;
        var hr = SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var buffer);
        try { return hr == 0 ? Marshal.PtrToStringUni(buffer) + rest : path; }
        finally { Marshal.FreeCoTaskMem(buffer); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>The program's icon executable and, while its folder is still there, the executables at its top level.</summary>
    private static IEnumerable<string> ProgramExecutables(InstalledProgram program)
    {
        var paths = new List<string>();
        if (!string.IsNullOrEmpty(program.DisplayIconPath)) paths.Add(program.DisplayIconPath);
        try
        {
            if (Directory.Exists(program.InstallLocation))
                paths.AddRange(Directory.EnumerateFiles(program.InstallLocation, "*.exe").Take(50));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Registry scan: {program.InstallLocation}: {ex.Message}");
        }
        return paths;
    }

    private void ScanStartupEntries(List<LeftoverItem> leftovers)
    {
        var runKeys = new[] {
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", global::Microsoft.Win32.Registry.LocalMachine, "HKLM"),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", global::Microsoft.Win32.Registry.LocalMachine, "HKLM"),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", UserContext.Current.Hive, "HKCU"),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", UserContext.Current.Hive, "HKCU"),
        };

        foreach (var (regPath, hive, prefix) in runKeys)
        {
            try
            {
                using var runKey = hive.OpenSubKey(regPath);
                if (runKey == null) continue;

                foreach (var valueName in runKey.GetValueNames())
                {
                    var valueData = runKey.GetValue(valueName) as string ?? "";
                    if (MatchesProgram(valueName) || MatchesProgram(valueData))
                    {
                        leftovers.Add(new LeftoverItem
                        {
                            Path = $@"{prefix}\{regPath}\{valueName}",
                            DisplayPath = $@"{prefix}\{regPath} -> {valueName}",
                            Type = LeftoverType.RegistryValue,
                            Confidence = LeftoverConfidence.Safe,
                            IsSelected = true,
                            Details = $"Startup entry: {valueData}"
                        });
                    }
                }
            }
            catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Services and drivers left behind by the program, report-only: the SCM
    /// owns that database and DeepPurge doesn't delete services yet. A match
    /// needs the service's executable inside the install folder (a folder
    /// boundary, so C:\Apps\FooBar isn't C:\Apps\Foo) or, failing that, the
    /// service's name matching the program.
    /// </summary>
    private void ScanServices(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        var installFolder = program.InstallLocation;
        try
        {
            using var servicesKey = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (servicesKey == null) return;

            foreach (var serviceName in servicesKey.GetSubKeyNames())
            {
                try
                {
                    using var svcKey = servicesKey.OpenSubKey(serviceName);
                    if (svcKey == null) continue;
                    var imagePath = svcKey.GetValue("ImagePath") as string ?? "";
                    var byImage = !string.IsNullOrEmpty(installFolder) && ServiceBelongsTo(imagePath, installFolder);
                    if (!byImage && !MatchesProgram(serviceName)) continue;

                    var type = svcKey.GetValue("Type") is int t ? t : 0;
                    var start = svcKey.GetValue("Start") is int s ? s : -1;
                    leftovers.Add(new LeftoverItem
                    {
                        Path = $@"HKLM\SYSTEM\CurrentControlSet\Services\{serviceName}",
                        DisplayPath = $@"Service: {serviceName}",
                        Type = LeftoverType.Service,
                        Confidence = IsEarlyStartDriver(type, start) || !byImage
                            ? LeftoverConfidence.Risky
                            : LeftoverConfidence.Moderate,
                        IsSelected = false,
                        Details = DescribeService(imagePath, type, start, byImage),
                    });
                }
                catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
    }

    internal static bool ServiceBelongsTo(string imagePath, string installFolder)
    {
        var exe = ServiceExecutable(imagePath);
        if (exe.Length == 0 || !Uninstall.UninstallLaunchPolicy.TryNormalizeFolder(installFolder, out var folder))
            return false;
        // A drive root or known folder isn't a program's own folder.
        if (string.Equals(Path.GetPathRoot(folder), folder, StringComparison.OrdinalIgnoreCase) ||
            Safety.KnownFolders.IsKnownFolder(folder))
            return false;
        return exe.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The executable a service ImagePath runs, as a full path, or empty.</summary>
    internal static string ServiceExecutable(string? imagePath)
        => Execution.CommandImage.ExecutableOf(imagePath);

    private static bool IsEarlyStartDriver(int type, int start)
        => (type & 0x3) != 0 && start is 0 or 1;

    internal static string DescribeService(string imagePath, int type, int start, bool byImage)
    {
        var kind = (type & 0x1) != 0 ? "Kernel driver"
            : (type & 0x2) != 0 ? "File system driver"
            : (type & 0x40) != 0 ? "Per-user service"
            : "Service";
        var startText = start switch
        {
            0 => "boot start",
            1 => "system start",
            2 => "automatic start",
            3 => "manual start",
            4 => "disabled",
            _ => "unknown start",
        };
        var warning = IsEarlyStartDriver(type, start)
            ? " Windows loads this driver while starting, so removing it the wrong way can stop Windows from booting."
            : "";
        var match = byImage ? "" : " Matched by name only.";
        return $"{kind}, {startText}. Image: {imagePath}.{match} DeepPurge doesn't remove services: remove it from Services, or with the vendor's tool.{warning}";
    }

    private void ScanFirewallRules(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        if (string.IsNullOrEmpty(program.InstallLocation)) return;
        var installPath = program.InstallLocation.ToLowerInvariant();

        try
        {
            using var fwKey = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules");
            if (fwKey == null) return;

            foreach (var ruleName in fwKey.GetValueNames())
            {
                var ruleData = fwKey.GetValue(ruleName) as string ?? "";
                if (ruleData.ToLowerInvariant().Contains(installPath) || MatchesProgram(ruleName))
                {
                    leftovers.Add(new LeftoverItem
                    {
                        Path = $@"FirewallRule:{ruleName}",
                        DisplayPath = $@"Firewall Rule: {ruleName}",
                        Type = LeftoverType.RegistryValue,
                        Confidence = LeftoverConfidence.Safe,
                        IsSelected = true,
                        Details = "Windows Firewall rule"
                    });
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
    }

    private void ScanMuiCache(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        if (string.IsNullOrEmpty(program.InstallLocation)) return;
        var installPrefix = program.InstallLocation.TrimEnd('\\') + @"\";

        try
        {
            using var muiKey = UserContext.Current.Hive.OpenSubKey(
                MuiCacheKey["HKCU\\".Length..]);
            if (muiKey == null) return;

            foreach (var valueName in muiKey.GetValueNames())
            {
                if (valueName.StartsWith(installPrefix, StringComparison.OrdinalIgnoreCase))
                    leftovers.Add(CreateMuiCacheLeftover(valueName));
            }
        }
        catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
    }

    /// <summary>
    /// A MuiCache row is a value under the MuiCache key whose name is a
    /// full path (<c>C:\App\app.exe.FriendlyAppName</c>), so the key and the
    /// value name are carried separately rather than joined into one path.
    /// It's a cache Windows rebuilds, so it's listed for review, not ticked.
    /// </summary>
    internal static LeftoverItem CreateMuiCacheLeftover(string valueName) => new()
    {
        Path = $@"{MuiCacheKey}\{valueName}",
        DisplayPath = $"MUI Cache: {valueName}",
        RegistryKeyPath = MuiCacheKey,
        RegistryValueName = valueName,
        Type = LeftoverType.RegistryValue,
        Confidence = LeftoverConfidence.Moderate,
        IsSelected = false,
        Details = "Application name cache entry",
    };

    private void ScanShellExtensions(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        var shellPaths = new[] {
            @"*\shellex\ContextMenuHandlers",
            @"Directory\shellex\ContextMenuHandlers",
            @"Folder\shellex\ContextMenuHandlers",
            @"Directory\Background\shellex\ContextMenuHandlers",
        };

        foreach (var shellPath in shellPaths)
        {
            try
            {
                using var shellKey = global::Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(shellPath);
                if (shellKey == null) continue;

                foreach (var handlerName in shellKey.GetSubKeyNames())
                {
                    if (MatchesProgram(handlerName))
                    {
                        leftovers.Add(new LeftoverItem
                        {
                            Path = $@"HKCR\{shellPath}\{handlerName}",
                            DisplayPath = $@"Shell Extension: {handlerName}",
                            Type = LeftoverType.RegistryKey,
                            Confidence = LeftoverConfidence.Moderate,
                            IsSelected = false,
                            Details = "Context menu shell extension"
                        });
                    }
                }
            }
            catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
        }
    }

    private void ScanAppCompatFlags(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        if (string.IsNullOrEmpty(program.InstallLocation)) return;
        var installPath = program.InstallLocation.ToLowerInvariant();

        var compatPaths = new[] {
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers",
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Custom",
        };

        foreach (var compatPath in compatPaths)
        {
            try
            {
                using var key = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(compatPath);
                if (key == null) continue;

                foreach (var valueName in key.GetValueNames())
                {
                    if (valueName.ToLowerInvariant().Contains(installPath))
                    {
                        leftovers.Add(new LeftoverItem
                        {
                            Path = $@"HKLM\{compatPath}\{Path.GetFileName(valueName)}",
                            DisplayPath = $@"Compat Flag: {Path.GetFileName(valueName)}",
                            Type = LeftoverType.RegistryValue,
                            Confidence = LeftoverConfidence.Safe,
                            IsSelected = true,
                            Details = "Application compatibility flag"
                        });
                    }
                }
            }
            catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
        }
    }

    private void ScanMsiData(InstalledProgram program, List<LeftoverItem> leftovers)
    {
        // Convert GUID to MSI compressed GUID format and search
        var guid = program.RegistryKeyName;
        if (!Guid.TryParse(guid, out _)) return;

        var msiPaths = new[] {
            $@"SOFTWARE\Classes\Installer\Products",
            $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData",
        };

        foreach (var msiPath in msiPaths)
        {
            try
            {
                SearchKeyRecursive(global::Microsoft.Win32.Registry.LocalMachine, msiPath,
                    guid.Replace("{", "").Replace("}", "").Replace("-", ""),
                    "HKLM", leftovers, 2);
            }
            catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
        }
    }

    private void SearchKeyRecursive(RegistryKey hive, string path, string searchTerm,
        string prefix, List<LeftoverItem> leftovers, int maxDepth, int currentDepth = 0)
    {
        if (currentDepth >= maxDepth) return;
        try
        {
            using var key = hive.OpenSubKey(path);
            if (key == null) return;

            foreach (var subName in key.GetSubKeyNames())
            {
                if (subName.Contains(searchTerm, StringComparison.OrdinalIgnoreCase))
                {
                    var fullPath = $@"{prefix}\{path}\{subName}";
                    leftovers.Add(new LeftoverItem
                    {
                        Path = fullPath,
                        DisplayPath = fullPath,
                        Type = LeftoverType.RegistryKey,
                        Confidence = LeftoverConfidence.Moderate,
                        IsSelected = false,
                        Details = "MSI installer data"
                    });
                }
                else
                {
                    SearchKeyRecursive(hive, $@"{path}\{subName}", searchTerm,
                        prefix, leftovers, maxDepth, currentDepth + 1);
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Registry scan: {ex.Message}"); }
    }

    private static bool RegistryKeyExists(string path)
    {
        try
        {
            var split = path.IndexOf('\\');
            if (split <= 0) return false;
            var hive = path[..split].ToUpperInvariant();
            var sub = path[(split + 1)..];
            RegistryKey? baseKey = hive switch
            {
                "HKLM" or "HKEY_LOCAL_MACHINE" => global::Microsoft.Win32.Registry.LocalMachine,
                "HKCU" or "HKEY_CURRENT_USER" => UserContext.Current.Hive,
                "HKCR" or "HKEY_CLASSES_ROOT" => global::Microsoft.Win32.Registry.ClassesRoot,
                _ => null,
            };
            if (baseKey == null) return false;
            using var key = baseKey.OpenSubKey(sub);
            return key != null;
        }
        catch { return false; }
    }

    private static string ExtractExeName(string uninstallString)
    {
        if (string.IsNullOrEmpty(uninstallString)) return "";
        var path = uninstallString.Trim();
        if (path.StartsWith('"'))
        {
            var end = path.IndexOf('"', 1);
            if (end > 0) path = path[1..end];
        }
        else
        {
            var space = path.IndexOf(' ');
            if (space > 0) path = path[..space];
        }
        try { return Path.GetFileName(path); }
        catch { return ""; }
    }
}
