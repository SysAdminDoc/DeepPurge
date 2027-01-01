using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using DeepPurge.Core.App;
using DeepPurge.Core.Cleaning;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.FileSystem;

namespace DeepPurge.Core.Data;

public class LeftoverSignature
{
    public string Name { get; set; } = "";
    public List<string> Aliases { get; set; } = new();
    public List<string> Files { get; set; } = new();
    public List<string> Registry { get; set; } = new();
}

public class LeftoverMatch
{
    public List<string> FilePaths { get; set; } = new();
    public List<string> RegistryPaths { get; set; } = new();
}

public static class LeftoverSignatureDb
{
    // The bundled file uses lowercase keys; default options are
    // case-sensitive and would load every record with empty lists.
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly Lazy<List<LeftoverSignature>> _signatures = new(Load);

    internal static IReadOnlyList<LeftoverSignature> Signatures => _signatures.Value;

    public static LeftoverMatch? FindMatch(string displayName)
    {
        var sig = FindSignature(displayName);
        if (sig == null) return null;

        var match = new LeftoverMatch();
        foreach (var pattern in sig.Files)
        foreach (var expanded in ExpandPattern(pattern))
        {
            if (expanded.Contains('*'))
            {
                var dir = Path.GetDirectoryName(expanded);
                var glob = Path.GetFileName(expanded);
                if (dir != null && Directory.Exists(dir))
                {
                    try
                    {
                        foreach (var d in Directory.GetDirectories(dir, glob))
                            match.FilePaths.Add(d);
                    }
                    catch (Exception ex) { Log.Warn($"Signature glob '{glob}' in '{dir}': {ex.Message}"); }
                }
            }
            else if ((Directory.Exists(expanded) || File.Exists(expanded)) &&
                     !match.FilePaths.Contains(expanded, StringComparer.OrdinalIgnoreCase))
            {
                match.FilePaths.Add(expanded);
            }
        }

        foreach (var regPath in sig.Registry)
            match.RegistryPaths.Add(regPath);

        return (match.FilePaths.Count > 0 || match.RegistryPaths.Count > 0) ? match : null;
    }

    /// <summary>
    /// The record whose alias best names the program: the alias's words must
    /// appear in order as whole words of the display name, the alias with the
    /// most words wins, and an alias under three characters only matches a
    /// display name that is exactly that alias.
    /// </summary>
    internal static LeftoverSignature? FindSignature(string displayName)
        => FindSignature(displayName, _signatures.Value);

    internal static LeftoverSignature? FindSignature(string displayName, IEnumerable<LeftoverSignature> signatures)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;
        var words = Words(displayName);
        LeftoverSignature? best = null;
        var bestScore = 0;
        foreach (var sig in signatures)
        {
            foreach (var alias in sig.Aliases)
            {
                var score = AliasScore(displayName, words, alias);
                if (score > bestScore)
                {
                    best = sig;
                    bestScore = score;
                }
            }
        }
        return best;
    }

    private static int AliasScore(string displayName, string[] words, string alias)
    {
        if (string.IsNullOrWhiteSpace(alias)) return 0;
        var trimmed = alias.Trim();
        if (trimmed.Length < 3)
            return displayName.Trim().Equals(trimmed, StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        var aliasWords = Words(trimmed);
        if (aliasWords.Length == 0 || aliasWords.Length > words.Length) return 0;
        for (var start = 0; start + aliasWords.Length <= words.Length; start++)
        {
            var all = true;
            for (var i = 0; i < aliasWords.Length && all; i++)
                all = words[start + i].Equals(aliasWords[i], StringComparison.OrdinalIgnoreCase);
            if (all) return aliasWords.Length;
        }
        return 0;
    }

    private static string[] Words(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isWordChar = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isWordChar && start < 0) start = i;
            else if (!isWordChar && start >= 0)
            {
                words.Add(text[start..i]);
                start = -1;
            }
        }
        return words.ToArray();
    }

    /// <summary>
    /// Default folders a developer can move with an environment variable.
    /// When the desktop user sets the variable, its folder stands in for
    /// the default (see <see cref="RedirectedFolders"/>).
    /// </summary>
    private static readonly Dictionary<string, string> RedirectableFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"%AppData%\npm-cache"] = "npm_config_cache",
        [@"%LocalAppData%\npm-cache"] = "npm_config_cache",
        [@"%UserProfile%\.cargo"] = "CARGO_HOME",
        [@"%UserProfile%\.rustup"] = "RUSTUP_HOME",
    };

    internal static IReadOnlyList<string> ExpandPattern(string pattern)
    {
        var expanded = UserContext.Current.ExpandVariables(pattern);
        return RedirectableFolders.TryGetValue(pattern, out var variable)
            ? RedirectedFolders.Resolve(variable, expanded)
            : new[] { expanded };
    }

    public record OrphanResult(string ProgramName, LeftoverMatch Match);

    public static List<OrphanResult> ScanForOrphans(ISet<string> installedNames)
    {
        var orphans = new List<OrphanResult>();

        foreach (var sig in _signatures.Value)
        {
            if (installedNames.Any(n => FindSignature(n, new[] { sig }) != null))
                continue;

            var match = new LeftoverMatch();
            foreach (var pattern in sig.Files)
            foreach (var expanded in ExpandPattern(pattern))
            {
                if (expanded.Contains('*'))
                {
                    var dir = Path.GetDirectoryName(expanded);
                    var glob = Path.GetFileName(expanded);
                    if (dir != null && Directory.Exists(dir))
                    {
                        try { foreach (var d in Directory.GetDirectories(dir, glob)) match.FilePaths.Add(d); }
                        catch { /* skip inaccessible */ }
                    }
                }
                else if ((Directory.Exists(expanded) || File.Exists(expanded)) &&
                         !match.FilePaths.Contains(expanded, StringComparer.OrdinalIgnoreCase))
                {
                    match.FilePaths.Add(expanded);
                }
            }

            foreach (var regPath in sig.Registry)
            {
                try
                {
                    var parts = regPath.Split('\\', 2);
                    if (parts.Length < 2) continue;
                    var hive = parts[0].ToUpperInvariant() switch
                    {
                        "HKLM" => Microsoft.Win32.Registry.LocalMachine,
                        "HKCU" => UserContext.Current.Hive,
                        "HKCR" => Microsoft.Win32.Registry.ClassesRoot,
                        _ => null
                    };
                    if (hive == null) continue;
                    using var key = hive.OpenSubKey(parts[1]);
                    if (key != null) match.RegistryPaths.Add(regPath);
                }
                catch { /* skip inaccessible */ }
            }

            if (match.FilePaths.Count > 0 || match.RegistryPaths.Count > 0)
                orphans.Add(new OrphanResult(sig.Name, match));
        }

        return orphans;
    }

    /// <summary>
    /// Parses a signature file and checks each record names a program, at
    /// least one alias and at least one path. Returns the records, or null
    /// with the reason.
    /// </summary>
    internal static List<LeftoverSignature>? Parse(byte[] bytes, out string reason)
    {
        List<LeftoverSignature>? records;
        try
        {
            records = JsonSerializer.Deserialize<List<LeftoverSignature>>(
                System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), JsonOptions);
        }
        catch (JsonException ex)
        {
            reason = $"it isn't valid signature JSON: {ex.Message}";
            return null;
        }
        if (records is null || records.Count == 0)
        {
            reason = "it holds no signature records";
            return null;
        }
        var bad = records.FirstOrDefault(r =>
            string.IsNullOrWhiteSpace(r.Name) ||
            !r.Aliases.Any(a => !string.IsNullOrWhiteSpace(a)) ||
            r.Files.Count + r.Registry.Count == 0);
        if (bad is not null)
        {
            reason = $"the record '{bad.Name}' needs a name, an alias and at least one path";
            return null;
        }
        reason = "";
        return records;
    }

    private static List<LeftoverSignature> Load() => Load(DataPaths.Cleaners, CleanerApprovals.Production);

    internal static List<LeftoverSignature> Load(string cleanersDir, CleanerApprovals approvals)
    {
        var all = new List<LeftoverSignature>();

        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("leftover-signatures.json", StringComparison.OrdinalIgnoreCase));
            if (resourceName != null)
            {
                using var stream = asm.GetManifestResourceStream(resourceName);
                if (stream != null)
                {
                    var embedded = JsonSerializer.Deserialize<List<LeftoverSignature>>(stream, JsonOptions);
                    if (embedded != null) all.AddRange(embedded);
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Failed to load embedded signatures: {ex.Message}"); }

        // Signature matches count as strong leftover evidence, so a file in
        // the per-user Cleaners folder counts only once an administrator has
        // approved its exact bytes, like a cleaner definition.
        try
        {
            if (Directory.Exists(cleanersDir))
            {
                foreach (var file in Directory.GetFiles(cleanersDir, "*.signatures.json"))
                {
                    try
                    {
                        var bytes = File.ReadAllBytes(file);
                        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                        if (!approvals.IsApproved(file, sha256))
                        {
                            Log.Warn($"Ignoring {Path.GetFileName(file)}: it isn't approved. Review it, then run 'deeppurgecli cleaners approve \"{file}\"'.");
                            continue;
                        }
                        var external = Parse(bytes, out var reason);
                        if (external == null)
                        {
                            Log.Warn($"Ignoring {Path.GetFileName(file)}: {reason}.");
                            continue;
                        }
                        foreach (var ext in external)
                        {
                            var existing = all.FindIndex(s =>
                                s.Name.Equals(ext.Name, StringComparison.OrdinalIgnoreCase));
                            if (existing >= 0)
                                all[existing] = ext;
                            else
                                all.Add(ext);
                        }
                    }
                    catch (Exception ex) { Log.Warn($"Failed to load {file}: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Failed to scan external signatures: {ex.Message}"); }

        return all;
    }
}
