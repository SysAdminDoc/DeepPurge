using DeepPurge.Core.App;

namespace DeepPurge.Core.FileSystem;

/// <summary>
/// The desktop user's OneDrive folders. A program installed inside one is
/// synced like any other file, so removing it here can be undone by OneDrive
/// putting it back from the cloud or another PC.
/// </summary>
public static class OneDriveFolders
{
    private static readonly string[] Variables = { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" };

    public static IReadOnlyList<string> Roots()
        => Variables.Select(v => UserContext.Current.EnvironmentFolder(v))
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>A note for a removed program whose folder is inside OneDrive, or empty.</summary>
    public static string ReinstallNote(string? installFolder) => ReinstallNote(installFolder, Roots());

    internal static string ReinstallNote(string? installFolder, IEnumerable<string> roots)
    {
        if (!Uninstall.UninstallLaunchPolicy.TryNormalizeFolder(installFolder ?? "", out var folder)) return string.Empty;
        foreach (var raw in roots)
        {
            if (!Uninstall.UninstallLaunchPolicy.TryNormalizeFolder(raw, out var root)) continue;
            if (folder.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return "Its folder is inside OneDrive, which can put it back from the cloud or another PC. Delete it from OneDrive online too.";
        }
        return string.Empty;
    }
}
