using global::Microsoft.Win32;
using DeepPurge.Core.App;

namespace DeepPurge.Core.Diagnostics;

/// <summary>A drive letter the desktop user mapped to a network share.</summary>
public sealed record MappedDrive(char Letter, string RemotePath);

/// <summary>
/// Network drives belong to the logon session that mapped them. An elevated
/// process runs in another session (always under Administrator Protection),
/// so a drive the user mapped isn't there for it, and a scan of that letter
/// comes back empty. This finds those drives so the scan can say so and
/// suggest the UNC path, which works from any session.
/// </summary>
public static class MappedDrives
{
    /// <summary>The desktop user's mapped drives that this process can't see.</summary>
    public static IReadOnlyList<MappedDrive> HiddenFromThisProcess()
    {
        if (!UserIdentity.IsProcessElevated) return Array.Empty<MappedDrive>();
        try
        {
            using var network = UserContext.Current.Hive.OpenSubKey("Network");
            return Hidden(network, letter => Directory.Exists($@"{letter}:\"));
        }
        catch (Exception ex)
        {
            Log.Warn($"Mapped drives: {ex.Message}");
            return Array.Empty<MappedDrive>();
        }
    }

    internal static IReadOnlyList<MappedDrive> Hidden(RegistryKey? network, Func<char, bool> visible)
    {
        var hidden = new List<MappedDrive>();
        if (network is null) return hidden;
        foreach (var name in network.GetSubKeyNames())
        {
            if (name.Length != 1 || !char.IsAsciiLetter(name[0])) continue;
            var letter = char.ToUpperInvariant(name[0]);
            using var drive = network.OpenSubKey(name);
            if (drive?.GetValue("RemotePath") is not string remote || remote.Length == 0) continue;
            if (!visible(letter)) hidden.Add(new MappedDrive(letter, remote));
        }
        return hidden;
    }

    /// <summary>Why a scan of <paramref name="path"/> would come back empty, or empty when it won't for this reason.</summary>
    public static string Explain(string? path) => Explain(path, HiddenFromThisProcess());

    internal static string Explain(string? path, IReadOnlyList<MappedDrive> hidden)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length < 2 || path[1] != ':') return string.Empty;
        var letter = char.ToUpperInvariant(path[0]);
        var drive = hidden.FirstOrDefault(d => d.Letter == letter);
        if (drive is null) return string.Empty;
        var rest = path.Length > 2 ? path[2..].TrimStart('\\', '/') : string.Empty;
        var unc = rest.Length > 0 ? $@"{drive.RemotePath.TrimEnd('\\')}\{rest}" : drive.RemotePath;
        return $"{letter}: is a network drive mapped in your own session, and DeepPurge runs elevated, so it can't see it. Use {unc} instead.";
    }
}
