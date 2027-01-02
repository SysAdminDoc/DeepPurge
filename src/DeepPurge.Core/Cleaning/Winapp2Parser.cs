using System.Text.RegularExpressions;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Cleaning;

/// <summary>
/// Supported OS gates from <c>DetectOS=</c>. winapp2 uses a short string like
/// "10.0|" (≥Win10), "6.0|6.3" (Vista..8.1). We only *parse* the gate — the
/// runner decides whether to honour it based on the current OS version.
/// </summary>
public enum Winapp2OsMatch { Any, Matched, Excluded }

/// <summary>
/// One <c>[EntryName]</c> section from a <c>winapp2.ini</c> file.
///
/// winapp2 distinguishes five *independent* directive families that were
/// previously collapsed into a single "Detect" bucket — which incorrectly
/// fed OS-version strings into the registry-key check and suppressed every
/// applicable rule that had an OS gate.
/// </summary>
public class Winapp2Entry
{
    public string Section       { get; set; } = "";
    public string LangSecRef    { get; set; } = "";
    public string Group         { get; set; } = "";           // Section=Games (named group, used instead of LangSecRef)
    public string Default       { get; set; } = "false";

    // CCleaner's numeric groups, as used by the current winapp2.ini. Codes
    // not listed here are shown as the number itself.
    private static readonly Dictionary<string, string> LangSecRefNames = new(StringComparer.Ordinal)
    {
        ["3006"] = "Microsoft Edge",
        ["3021"] = "Applications",
        ["3022"] = "Internet",
        ["3023"] = "Multimedia",
        ["3024"] = "Utilities",
        ["3025"] = "Windows",
        ["3026"] = "Firefox",
        ["3027"] = "Opera",
        ["3029"] = "Google Chrome",
        ["3030"] = "Thunderbird",
        ["3032"] = "CCleaner Browser",
        ["3033"] = "Vivaldi",
        ["3034"] = "Brave",
        ["3035"] = "Opera GX",
        ["3036"] = "Spotify",
        ["3037"] = "Avast Secure Browser",
        ["3038"] = "AVG Secure Browser",
        ["3039"] = "Arc",
        ["3043"] = "Norton Secure Browser",
        ["3044"] = "Avira Secure Browser",
    };

    /// <summary>Readable group name: the Section= name, else the LangSecRef's name, else the raw code.</summary>
    public string CategoryName =>
        !string.IsNullOrWhiteSpace(Group) ? Group
        : LangSecRefNames.TryGetValue(LangSecRef, out var name) ? name
        : LangSecRef;
    public string DetectOS      { get; set; } = "";           // "10.0|"
    public string SpecialDetect { get; set; } = "";           // DET_CHROME, DET_FIREFOX, ...
    public List<string> Detect    { get; } = new();           // reg keys (presence gate)
    public List<string> DetectFile{ get; } = new();           // file/dir paths (presence gate)
    public List<string> Warning   { get; } = new();
    public List<string> FileKeys  { get; } = new();           // FileKey1=path|spec[|RECURSE|REMOVESELF]
    public List<string> RegKeys   { get; } = new();           // RegKey1=HKCU\...
    public List<string> ExcludeKeys { get; } = new();

    public bool IsApplicable()
    {
        if (!OsMatchesDetectOs(DetectOS)) return false;
        if (!string.IsNullOrEmpty(SpecialDetect) && !EvaluateSpecialDetect(SpecialDetect)) return false;
        foreach (var det in Detect) if (!RegistryKeyExists(det)) return false;
        foreach (var f in DetectFile)
        {
            if (!Winapp2Paths.TryExpand(f, out var expanded, out _)) return false;
            if (Winapp2Paths.MatchWildcardPath(expanded, lastMayBeFile: true, limit: 1).Count == 0) return false;
        }
        return true;
    }

    /// <summary>
    /// Checks every directive this runner acts on. An entry with syntax we
    /// don't support (an unknown ExcludeKey type, a RegKey with extra fields,
    /// an unexpandable variable) is skipped as a whole, with the reason, rather
    /// than run with part of its rules ignored.
    /// </summary>
    public bool TryValidate(out string reason)
    {
        foreach (var fileKey in FileKeys)
        {
            if (!Winapp2FileKey.TryParse(fileKey, out var parsed, out reason)) return false;
            if (CleanerDefinitionRunner.IsProtectedCleanerPath(parsed.Directory))
            {
                reason = $"FileKey targets protected Windows package-manager state: {fileKey}";
                return false;
            }
        }

        foreach (var regKey in RegKeys)
        {
            if (!Winapp2RegKey.TryParse(regKey, out var parsed, out reason)) return false;
            if (!SafetyGuard.IsRegistryPathSafeToDelete(parsed.CanonicalTarget))
            {
                reason = $"RegKey targets a protected registry location: {regKey}";
                return false;
            }
        }

        foreach (var excludeKey in ExcludeKeys)
            if (!Winapp2Exclusion.TryParse(excludeKey, out _, out reason)) return false;

        reason = "";
        return true;
    }

    private static bool EvaluateSpecialDetect(string token)
    {
        return token.ToUpperInvariant() switch
        {
            "DET_CHROME"      => AnyKeyExists(@"HKCU\Software\Google\Chrome", @"HKLM\SOFTWARE\Google\Chrome\BLBeacon"),
            "DET_FIREFOX"     => AnyKeyExists(@"HKLM\SOFTWARE\Mozilla\Mozilla Firefox", @"HKCU\Software\Mozilla\Firefox"),
            "DET_OPERA"       => AnyKeyExists(@"HKCU\Software\Opera Software", @"HKLM\SOFTWARE\Opera Software"),
            "DET_THUNDERBIRD" => AnyKeyExists(@"HKLM\SOFTWARE\Mozilla\Mozilla Thunderbird", @"HKCU\Software\Mozilla\Thunderbird"),
            "DET_EDGE"        => AnyKeyExists(@"HKLM\SOFTWARE\Microsoft\Edge", @"HKCU\Software\Microsoft\Edge"),
            "DET_SAFARI"      => RegistryKeyExists(@"HKLM\SOFTWARE\Apple Computer, Inc.\Safari"),
            "DET_SEAMONKEY"   => AnyKeyExists(@"HKLM\SOFTWARE\Mozilla\SeaMonkey", @"HKCU\Software\Mozilla\SeaMonkey"),
            "DET_WATERFOX"    => AnyKeyExists(@"HKLM\SOFTWARE\Waterfox", @"HKCU\Software\Waterfox"),
            "DET_PALE_MOON"   => AnyKeyExists(@"HKLM\SOFTWARE\Mozilla\Pale Moon", @"HKCU\Software\Mozilla\Pale Moon"),
            _ => true, // unknown token: allow — FileKey paths will no-op if the app is absent
        };
    }

    private static bool AnyKeyExists(params string[] paths)
    {
        foreach (var p in paths) if (RegistryKeyExists(p)) return true;
        return false;
    }

    private static bool OsMatchesDetectOs(string gate)
    {
        if (string.IsNullOrWhiteSpace(gate)) return true;
        // Format: min|max  (either can be blank, meaning "open-ended").
        var parts = gate.Split('|');
        var min = parts.Length > 0 ? parts[0].Trim() : "";
        var max = parts.Length > 1 ? parts[1].Trim() : "";
        var os = Environment.OSVersion.Version;
        if (!string.IsNullOrEmpty(min) && Version.TryParse(min, out var vmin) && os < vmin) return false;
        if (!string.IsNullOrEmpty(max) && Version.TryParse(max, out var vmax) && os > vmax) return false;
        return true;
    }

    internal static bool RegistryKeyExists(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var (hive, sub) = SplitHive(path);
            if (hive == null) return false;
            if (hive == Microsoft.Win32.RegistryHive.CurrentUser)
            {
                using var userKey = UserContext.Current.OpenHiveKey(sub);
                return userKey != null;
            }
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(hive.Value, Microsoft.Win32.RegistryView.Default);
            using var key = baseKey.OpenSubKey(sub);
            return key != null;
        }
        catch { return false; }
    }

    internal static (Microsoft.Win32.RegistryHive? Hive, string SubKey) SplitHive(string path)
    {
        var split = path.IndexOf('\\');
        if (split <= 0) return (null, "");
        var hiveName = path[..split].ToUpperInvariant();
        var sub = path[(split + 1)..];
        Microsoft.Win32.RegistryHive? hive = hiveName switch
        {
            "HKCU" or "HKEY_CURRENT_USER"  => Microsoft.Win32.RegistryHive.CurrentUser,
            "HKLM" or "HKEY_LOCAL_MACHINE" => Microsoft.Win32.RegistryHive.LocalMachine,
            "HKU"  or "HKEY_USERS"         => Microsoft.Win32.RegistryHive.Users,
            "HKCR" or "HKEY_CLASSES_ROOT"  => Microsoft.Win32.RegistryHive.ClassesRoot,
            _ => null,
        };
        return (hive, sub);
    }
}

/// <summary>
/// Parser for the community-maintained <c>winapp2.ini</c> cleaner database.
/// We route every INI key to the correct bucket so downstream applicability
/// checks don't cross-contaminate — a past bug collapsed OS gates and
/// numbered detect rules into the registry Detect list, excluding every
/// entry with a DetectOS.
/// </summary>
public static class Winapp2Parser
{
    public static List<Winapp2Entry> Parse(TextReader reader)
    {
        var list = new List<Winapp2Entry>();
        Winapp2Entry? cur = null;
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.TrimEnd();
            if (line.Length == 0) continue;
            if (line[0] == ';' || line[0] == '#') continue;

            if (line[0] == '[' && line[^1] == ']')
            {
                if (cur != null) list.Add(cur);
                cur = new Winapp2Entry { Section = line[1..^1] };
                continue;
            }
            if (cur == null) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();

            // Order matters: longest/most-specific prefixes first so
            // "DetectFile" doesn't get vacuumed into "Detect".
            if      (Eq(key, "LangSecRef"))    cur.LangSecRef    = val;
            else if (Eq(key, "Section"))        cur.Group         = val;
            else if (Eq(key, "Default"))        cur.Default       = val;
            else if (Eq(key, "DetectOS"))       cur.DetectOS      = val;
            else if (Eq(key, "SpecialDetect"))  cur.SpecialDetect = val;
            else if (Starts(key, "DetectFile")) cur.DetectFile.Add(val);
            else if (Starts(key, "Detect"))     cur.Detect.Add(val);     // Detect, Detect1..N
            else if (Starts(key, "Warning"))    cur.Warning.Add(val);
            else if (Starts(key, "ExcludeKey")) cur.ExcludeKeys.Add(val);
            else if (Starts(key, "FileKey"))    cur.FileKeys.Add(val);
            else if (Starts(key, "RegKey"))     cur.RegKeys.Add(val);
            // Unknown keys are ignored — winapp2 has many niche directives
            // and silent-skip is the correct behaviour for forward compat.
        }
        if (cur != null) list.Add(cur);
        return list;
    }

    public static List<Winapp2Entry> ParseFile(string path)
    {
        using var sr = new StreamReader(path, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return Parse(sr);
    }

    private static bool Eq(string a, string b)      => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Starts(string a, string b)  => a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Runner that applies applicable <see cref="Winapp2Entry"/> records, gated
/// through <see cref="SafetyGuard"/> and <see cref="DeleteOptions"/>. Honours
/// <see cref="DeleteOptions.DryRun"/> — reports sizes without deleting.
/// </summary>
public class Winapp2Runner
{
    public async Task<DeleteSummary> RunAsync(
        IEnumerable<Winapp2Entry> entries,
        DeleteOptions options,
        IProgress<DeleteProgress>? progress = null,
        CancellationToken ct = default)
    {
        var list = entries.ToList();
        int total = list.Count;
        var results = new List<DeletionResult>();

        await Task.Run(() =>
        {
            foreach (var entry in list)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new DeleteProgress(
                    results.Count,
                    total,
                    CurrentBytes(results, options.DryRun),
                    entry.Section,
                    false));

                if (!entry.IsApplicable())
                {
                    results.Add(DeletionExecutor.Skipped(
                        new DeletionRequest(entry.Section, Operation: "winapp2-rule"),
                        "Rule is not applicable."));
                    continue;
                }

                if (!entry.TryValidate(out var invalidReason))
                {
                    Log.Warn($"winapp2 entry '{entry.Section}' skipped: {invalidReason}");
                    results.Add(DeletionExecutor.Skipped(
                        new DeletionRequest(entry.Section, Operation: "winapp2-rule"),
                        $"Unsupported rule syntax: {invalidReason}"));
                    continue;
                }

                var exclusions = entry.ExcludeKeys
                    .Select(raw => Winapp2Exclusion.TryParse(raw, out var ex, out _) ? ex : null)
                    .OfType<Winapp2Exclusion>()
                    .ToList();

                foreach (var fk in entry.FileKeys)
                {
                    try { results.AddRange(RunFileKey(fk, exclusions, options, ct)); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Log.Warn($"winapp2 FileKey '{fk}' failed: {ex.Message}");
                        results.Add(DeletionExecutor.FailedExternal(
                            fk,
                            "winapp2-file-key",
                            ex.Message));
                    }
                }

                foreach (var rk in entry.RegKeys)
                {
                    try { results.Add(RunRegKey(rk, exclusions, options)); }
                    catch (Exception ex)
                    {
                        Log.Warn($"winapp2 RegKey '{rk}' failed: {ex.Message}");
                        results.Add(DeletionExecutor.FailedExternal(
                            rk,
                            "winapp2-regkey",
                            ex.Message));
                    }
                }
            }
        }, ct);

        return DeleteSummary.FromResults(results, options.DryRun);
    }

    // FileKey format: path|filespec[;filespec...][|RECURSE|REMOVESELF]
    private static List<DeletionResult> RunFileKey(
        string raw,
        IReadOnlyList<Winapp2Exclusion> exclusions,
        DeleteOptions opt,
        CancellationToken ct)
    {
        var results = new List<DeletionResult>();
        if (!Winapp2FileKey.TryParse(raw, out var key, out var invalid))
        {
            results.Add(DeletionExecutor.Skipped(
                new DeletionRequest(raw, IsDirectory: true, Operation: "winapp2-file-key"),
                invalid));
            return results;
        }

        // A "*" in a folder part ("%LocalAppData%\Packages\Microsoft.Windows*")
        // names every matching folder; each one is checked on its own.
        var dirs = Winapp2Paths.MatchWildcardPath(key.Directory, lastMayBeFile: false);
        if (dirs.Count == 0)
        {
            results.Add(DeletionExecutor.Skipped(
                new DeletionRequest(key.Directory, IsDirectory: true, Operation: "winapp2-file-key"),
                "Missing."));
            return results;
        }

        foreach (var dir in dirs)
            results.AddRange(RunFileKeyIn(dir, key, exclusions, opt, ct));
        return results;
    }

    private static List<DeletionResult> RunFileKeyIn(
        string dir,
        Winapp2FileKey key,
        IReadOnlyList<Winapp2Exclusion> exclusions,
        DeleteOptions opt,
        CancellationToken ct)
    {
        var results = new List<DeletionResult>();
        if (!SafetyGuard.IsPathSafeToDelete(dir))
        {
            results.Add(DeletionExecutor.Skipped(
                new DeletionRequest(dir, IsDirectory: true, Operation: "winapp2-file-key"),
                "The path is protected or invalid."));
            return results;
        }
        if (CleanerDefinitionRunner.IsProtectedCleanerPath(dir))
        {
            results.Add(DeletionExecutor.Skipped(
                new DeletionRequest(dir, IsDirectory: true, Operation: "winapp2-file-key"),
                "Protected Windows package-manager state."));
            return results;
        }

        // REMOVESELF implies RECURSE: the folder can only go once its contents have.
        var recurse = key.Recurse || key.RemoveSelf;
        var files = new List<string>();
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var spec in key.FileSpecs)
            {
                var matches = recurse
                    ? SafetyGuard.SafeEnumerateFiles(dir, spec)
                    : Directory.EnumerateFiles(dir, spec, SearchOption.TopDirectoryOnly);
                foreach (var file in matches)
                    if (seen.Add(file)) files.Add(file);
            }
        }
        catch
        {
            results.Add(DeletionExecutor.FailedExternal(
                dir,
                "winapp2-file-key",
                "The cleaner target could not be enumerated."));
            return results;
        }

        var executor = new DeletionExecutor();
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (exclusions.Any(e => e.ExcludesFile(file)))
            {
                results.Add(DeletionExecutor.Skipped(
                    new DeletionRequest(file, Operation: "winapp2-file"),
                    "Kept by the rule's ExcludeKey."));
                continue;
            }

            long size = 0;
            try { size = new FileInfo(file).Length; } catch { /* executor reports missing metadata */ }
            var result = executor.Execute(
                new DeletionRequest(file, ExpectedSizeBytes: size, Operation: "winapp2-file"),
                opt,
                ct);
            results.Add(result);
            if (result.IsConfirmed || result.IsPreview) removed.Add(file);
        }

        if (key.RemoveSelf)
            results.AddRange(RemoveEmptiedFolders(dir, removed, executor, opt, ct));
        return results;
    }

    /// <summary>
    /// REMOVESELF: removes the target folder and its subfolders bottom-up, but
    /// only those left with no files once this rule's matches are gone. Files
    /// the rule didn't match, or that an ExcludeKey kept, keep their folders.
    /// </summary>
    private static IEnumerable<DeletionResult> RemoveEmptiedFolders(
        string root,
        HashSet<string> removedFiles,
        DeletionExecutor executor,
        DeleteOptions opt,
        CancellationToken ct)
    {
        var folders = SafetyGuard.SafeEnumerateDirectories(root).ToList(); // deepest first
        folders.Add(root);

        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder)) continue;

            bool keep;
            try
            {
                keep = Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
                    .Any(entry => File.Exists(entry)
                        ? !removedFiles.Contains(entry)
                        : SafetyGuard.IsReparsePoint(entry) || (!opt.DryRun && Directory.Exists(entry)));
            }
            catch
            {
                keep = true;
            }

            if (keep)
            {
                yield return DeletionExecutor.Skipped(
                    new DeletionRequest(folder, IsDirectory: true, Operation: "winapp2-remove-self"),
                    "Folder still holds files this rule keeps.");
                continue;
            }

            yield return executor.Execute(
                new DeletionRequest(folder, IsDirectory: true, Operation: "winapp2-remove-self"),
                opt,
                ct);
        }
    }

    // RegKey format: HKCU\Software\X (whole key) or HKCU\Software\X|Value (one value)
    private static DeletionResult RunRegKey(
        string raw,
        IReadOnlyList<Winapp2Exclusion> exclusions,
        DeleteOptions opt)
    {
        if (!Winapp2RegKey.TryParse(raw, out var key, out var invalid))
            return DeletionExecutor.Skipped(new DeletionRequest(raw, Operation: "winapp2-regkey"), invalid);

        if (exclusions.Any(e => e.ExcludesRegistry(key.KeyPath)))
            return DeletionExecutor.Skipped(
                new DeletionRequest(key.CanonicalTarget, Operation: "winapp2-regkey"),
                "Kept by the rule's ExcludeKey.");

        var result = key.ValueName is null
            ? RegistryDeletion.DeleteKeyTree(key.KeyPath, "winapp2-regkey", opt.DryRun)
            : RegistryDeletion.DeleteValue(key.CanonicalTarget, "winapp2-regvalue", opt.DryRun);
        var outcome = result.Status switch
        {
            RegistryDeletionStatus.DryRun => DeletionOutcomeKind.Preview,
            RegistryDeletionStatus.Deleted => DeletionOutcomeKind.PermanentlyDeleted,
            RegistryDeletionStatus.SkippedMissing or
            RegistryDeletionStatus.SkippedMalformedPath or
            RegistryDeletionStatus.SkippedUnsafePath or
            RegistryDeletionStatus.SkippedSymlink or
            RegistryDeletionStatus.SkippedDrift => DeletionOutcomeKind.Skipped,
            _ => DeletionOutcomeKind.Failed,
        };
        if (outcome is DeletionOutcomeKind.Skipped or DeletionOutcomeKind.Failed)
            Log.Warn($"winapp2 RegKey '{raw}' skipped: {result.Status} {result.ErrorMessage}");
        return new DeletionResult(
            result.Path,
            outcome,
            0,
            "winapp2-regkey",
            outcome is DeletionOutcomeKind.Preview or DeletionOutcomeKind.PermanentlyDeleted
                ? null
                : result.ErrorMessage ?? result.Status.ToString(),
            Recoverable: result.Deleted);
    }

    private static long CurrentBytes(
        IReadOnlyList<DeletionResult> results,
        bool dryRun)
        => dryRun
            ? results.Where(r => r.IsPreview).Sum(r => r.SizeBytes)
            : results.Where(r => r.IsConfirmed).Sum(r => r.SizeBytes);
}

/// <summary>
/// Expands winapp2 path variables. Besides the environment, winapp2 uses
/// <c>%LocalLowAppData%</c> and <c>%Documents%</c>, which Windows doesn't
/// define; both resolve to the interactive user's folders, not the elevated
/// account's. A path with a variable left over after expansion is rejected.
/// </summary>
internal static class Winapp2Paths
{
    private static readonly Regex LeftoverVariable = new("%[A-Za-z0-9_()]+%", RegexOptions.CultureInvariant);

    internal static Func<string> LocalLowAppDataResolver { get; set; } = ResolveLocalLowAppData;
    internal static Func<string> DocumentsResolver { get; set; } = ResolveDocuments;

    public static bool TryExpand(string raw, out string expanded, out string reason)
    {
        expanded = string.Empty;
        var text = raw.Trim();
        if (text.Contains("%LocalLowAppData%", StringComparison.OrdinalIgnoreCase))
            text = ReplaceToken(text, "%LocalLowAppData%", LocalLowAppDataResolver());
        if (text.Contains("%Documents%", StringComparison.OrdinalIgnoreCase))
            text = ReplaceToken(text, "%Documents%", DocumentsResolver());
        text = UserContext.Current.ExpandVariables(text);

        var leftover = LeftoverVariable.Match(text);
        if (leftover.Success)
        {
            reason = $"unsupported variable {leftover.Value}";
            return false;
        }

        if (text.Contains("..", StringComparison.Ordinal) || !Path.IsPathFullyQualified(text))
        {
            reason = $"not an absolute path: {raw}";
            return false;
        }

        expanded = text;
        reason = string.Empty;
        return true;
    }

    private static string ReplaceToken(string text, string token, string value)
        => Regex.Replace(text, Regex.Escape(token), value.Replace("$", "$$"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string ResolveLocalLowAppData() => UserContext.Current.LocalLowAppData;

    private static string ResolveDocuments() => UserContext.Current.Documents;

    private static readonly char[] Wildcards = { '*', '?' };

    /// <summary>
    /// The existing folders (and, with <paramref name="lastMayBeFile"/>, files)
    /// an expanded winapp2 path names when its parts hold <c>*</c> or <c>?</c>.
    /// Each part is matched against one folder level, like Windows' own
    /// patterns. From the first wildcard part on, reparse points are never
    /// followed, so a junction can't lead a match somewhere else.
    /// </summary>
    public static List<string> MatchWildcardPath(string path, bool lastMayBeFile, int limit = 256)
    {
        if (path.IndexOfAny(Wildcards) < 0)
            return Directory.Exists(path) || (lastMayBeFile && File.Exists(path))
                ? new List<string> { path }
                : new List<string>();

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.IndexOfAny(Wildcards) >= 0) return new List<string>();
        var parts = path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);

        var current = new List<string> { root };
        var pastWildcard = false;
        for (int i = 0; i < parts.Length && current.Count > 0; i++)
        {
            var part = parts[i];
            var last = i == parts.Length - 1;
            var wild = part.IndexOfAny(Wildcards) >= 0;
            pastWildcard |= wild;
            var pattern = wild ? GlobToRegex(part) : null;
            var next = new List<string>();

            foreach (var folder in current)
            {
                IEnumerable<string> candidates;
                try
                {
                    candidates = pattern is null
                        ? new[] { Path.Combine(folder, part) }
                        : Directory.EnumerateDirectories(folder)
                            .Concat(last && lastMayBeFile ? Directory.EnumerateFiles(folder) : Enumerable.Empty<string>())
                            .Where(entry => pattern.IsMatch(Path.GetFileName(entry)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var candidate in candidates)
                {
                    var isFolder = Directory.Exists(candidate);
                    if (!isFolder && !(last && lastMayBeFile && File.Exists(candidate))) continue;
                    if (pastWildcard && SafetyGuard.IsReparsePoint(candidate)) continue;
                    next.Add(candidate);
                    if (next.Count >= limit) break;
                }
                if (next.Count >= limit) break;
            }
            current = next;
        }
        return current;
    }


    /// <summary>Converts a winapp2 file or folder pattern to an anchored, case-insensitive regex.</summary>
    public static Regex GlobToRegex(string glob, string suffix = "")
    {
        if (glob is "*.*") glob = "*";
        var body = Regex.Escape(glob).Replace(@"\*", "[^\\\\]*").Replace(@"\?", "[^\\\\]");
        return new Regex("^" + body + suffix + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

internal sealed record Winapp2FileKey(string Directory, IReadOnlyList<string> FileSpecs, bool Recurse, bool RemoveSelf)
{
    public static bool TryParse(string raw, out Winapp2FileKey key, out string reason)
    {
        key = null!;
        var parts = raw.Split('|');
        if (!Winapp2Paths.TryExpand(parts[0], out var dir, out reason))
        {
            reason = $"FileKey {reason}";
            return false;
        }

        var specs = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1])
            ? parts[1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : new[] { "*" };
        if (specs.Any(s => s.Contains('\\') || s.Contains('/')))
        {
            reason = $"FileKey file pattern holds a folder: {raw}";
            return false;
        }

        bool recurse = false, removeSelf = false;
        foreach (var flag in parts.Skip(2))
        {
            if (flag.Equals("RECURSE", StringComparison.OrdinalIgnoreCase)) recurse = true;
            else if (flag.Equals("REMOVESELF", StringComparison.OrdinalIgnoreCase)) removeSelf = true;
            else if (flag.Trim().Length > 0)
            {
                reason = $"FileKey flag '{flag}' isn't supported";
                return false;
            }
        }

        key = new Winapp2FileKey(dir.TrimEnd('\\'), specs, recurse, removeSelf);
        reason = string.Empty;
        return true;
    }
}

internal sealed record Winapp2RegKey(string KeyPath, string? ValueName)
{
    public string CanonicalTarget => ValueName is null ? KeyPath : $"{KeyPath}\\{ValueName}";

    public static bool TryParse(string raw, out Winapp2RegKey key, out string reason)
    {
        key = null!;
        var parts = raw.Split('|');
        if (parts.Length > 2)
        {
            reason = $"RegKey has more than one value field: {raw}";
            return false;
        }

        if (!RegistryDeletion.TryParseKeyPath(parts[0], out var target))
        {
            reason = $"RegKey isn't a registry key path: {raw}";
            return false;
        }

        string? value = parts.Length == 2 && parts[1].Trim().Length > 0 ? parts[1].Trim() : null;
        if (value != null && value.Contains('\\'))
        {
            reason = $"RegKey value name holds a backslash: {raw}";
            return false;
        }

        key = new Winapp2RegKey(target.CanonicalPath, value);
        reason = string.Empty;
        return true;
    }
}

/// <summary>
/// One <c>ExcludeKey</c>: <c>FILE|dir\|pattern</c> keeps matching files directly
/// in the folder, <c>PATH|dir\[|pattern]</c> keeps the folder's whole subtree
/// (or only matching files in it), <c>REG|key</c> keeps a registry key and
/// everything below it. Folder parts may hold wildcards.
/// </summary>
internal sealed class Winapp2Exclusion
{
    private readonly string _kind;
    private readonly Regex? _folder;
    private readonly Regex? _file;
    private readonly string? _registryKey;

    private Winapp2Exclusion(string kind, Regex? folder, Regex? file, string? registryKey)
    {
        _kind = kind;
        _folder = folder;
        _file = file;
        _registryKey = registryKey;
    }

    public static bool TryParse(string raw, out Winapp2Exclusion? exclusion, out string reason)
    {
        exclusion = null;
        var parts = raw.Split('|');
        var kind = parts[0].Trim().ToUpperInvariant();
        switch (kind)
        {
            case "FILE":
            case "PATH":
            {
                if (parts.Length < 2 || parts.Length > 3 ||
                    !Winapp2Paths.TryExpand(parts[1], out var dir, out reason))
                {
                    reason = $"ExcludeKey isn't a valid {kind} rule: {raw}";
                    return false;
                }

                var folder = Winapp2Paths.GlobToRegex(
                    dir.TrimEnd('\\'),
                    kind == "PATH" ? @"(\\.*)?" : "");
                var pattern = parts.Length == 3 && parts[2].Trim().Length > 0 ? parts[2].Trim() : null;
                if (kind == "FILE" && pattern == null)
                {
                    reason = $"ExcludeKey FILE rule names no file: {raw}";
                    return false;
                }

                exclusion = new Winapp2Exclusion(
                    kind,
                    folder,
                    pattern == null ? null : Winapp2Paths.GlobToRegex(pattern),
                    null);
                reason = string.Empty;
                return true;
            }
            case "REG":
            {
                if (parts.Length != 2 || !RegistryDeletion.TryParseKeyPath(parts[1], out var target))
                {
                    reason = $"ExcludeKey isn't a valid REG rule: {raw}";
                    return false;
                }

                exclusion = new Winapp2Exclusion(kind, null, null, target.CanonicalPath);
                reason = string.Empty;
                return true;
            }
            default:
                reason = $"ExcludeKey type '{parts[0]}' isn't supported";
                return false;
        }
    }

    public bool ExcludesFile(string filePath)
    {
        if (_folder == null) return false;
        var folder = Path.GetDirectoryName(filePath);
        if (folder == null || !_folder.IsMatch(folder)) return false;
        return _file == null || _file.IsMatch(Path.GetFileName(filePath));
    }

    public bool ExcludesRegistry(string keyPath)
    {
        if (_registryKey == null) return false;
        return keyPath.Equals(_registryKey, StringComparison.OrdinalIgnoreCase) ||
               keyPath.StartsWith(_registryKey + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
