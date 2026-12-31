using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace DeepPurge.Core.Schedule;

/// <summary>
/// SHA-256 values for the companion CLI and the native DLLs it loads, baked
/// in at build time. Build.ps1 publishes the CLI first, hashes its final
/// (signed) bytes and passes the list to the GUI build, so the GUI can tell
/// a genuine CLI from a swapped one before it schedules or launches it.
/// Each executable also carries the hashes of its own native DLLs
/// (<see cref="NativeMetadataKey"/>) so it can check them before loading.
/// The CLI can't vouch for its own executable.
/// </summary>
internal sealed record CompanionManifest(
    string? ExecutableSha256,
    IReadOnlyDictionary<string, string> Natives)
{
    internal const string ExecutableName = "DeepPurgeCli.exe";
    internal const string CompanionMetadataKey = "DeepPurge.CompanionManifest";
    internal const string NativeMetadataKey = "DeepPurge.NativeManifest";

    internal static readonly CompanionManifest Empty =
        new(null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    private static readonly Lazy<CompanionManifest> _current = new(LoadCompanion);
    private static readonly Lazy<CompanionManifest> _ownNatives = new(() =>
        Parse(ReadEntryMetadata(NativeMetadataKey)) with { ExecutableSha256 = null });

    /// <summary>
    /// What this process can verify about the CLI it would schedule: the GUI's
    /// companion list, or in the CLI its own natives only. Empty in a
    /// development build.
    /// </summary>
    internal static CompanionManifest Current => _current.Value;

    /// <summary>This executable's own native DLLs; empty in a development build.</summary>
    internal static CompanionManifest OwnNatives => _ownNatives.Value;

    internal bool IsEmpty => ExecutableSha256 is null && Natives.Count == 0;

    /// <summary>
    /// Parses <c>DeepPurgeCli.exe=&lt;sha256&gt;|e_sqlite3.dll=&lt;sha256&gt;</c>.
    /// Any malformed entry makes the whole manifest empty, which fails closed.
    /// </summary>
    internal static CompanionManifest Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Empty;
        string? exe = null;
        var natives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in text.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0) return Empty;
            var name = entry[..eq];
            var hash = entry[(eq + 1)..].ToUpperInvariant();
            if (!IsPlainFileName(name) || !IsSha256(hash)) return Empty;
            if (name.Equals(ExecutableName, StringComparison.OrdinalIgnoreCase))
                exe = hash;
            else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                natives[name] = hash;
            else
                return Empty;
        }
        return new CompanionManifest(exe, natives);
    }

    /// <summary>
    /// The store folder name for a CLI bundle: a hash over the sorted
    /// file names and hashes, so the folder name is bound to its content.
    /// </summary>
    internal static string ComputeBundleId(string executableSha256, IReadOnlyDictionary<string, string> natives)
    {
        var lines = natives
            .Select(kv => $"{kv.Key.ToLowerInvariant()}={kv.Value.ToUpperInvariant()}")
            .Append($"{ExecutableName.ToLowerInvariant()}={executableSha256.ToUpperInvariant()}")
            .OrderBy(l => l, StringComparer.Ordinal);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
        return Convert.ToHexString(digest)[..16];
    }

    private static CompanionManifest LoadCompanion()
    {
        var companion = ReadEntryMetadata(CompanionMetadataKey);
        if (!string.IsNullOrWhiteSpace(companion)) return Parse(companion);
        // The CLI's own list must never claim to vouch for an executable.
        return OwnNatives;
    }

    private static string? ReadEntryMetadata(string key)
    {
        try
        {
            return Assembly.GetEntryAssembly()?
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(m => m.Key == key)?.Value;
        }
        catch { return null; }
    }

    private static bool IsPlainFileName(string name)
        => name.Length is > 0 and < 128 &&
           name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
           name.IndexOfAny(new[] { '\\', '/', ':' }) < 0 &&
           name != "." && name != "..";

    private static bool IsSha256(string hash)
        => hash.Length == 64 && hash.All(Uri.IsHexDigit);
}
