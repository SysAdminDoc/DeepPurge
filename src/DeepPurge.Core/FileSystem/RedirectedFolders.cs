using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.FileSystem;

/// <summary>
/// Package caches a developer can move with an environment variable, which
/// Microsoft's Dev Drive guidance tells them to do (NUGET_PACKAGES,
/// npm_config_cache, PIP_CACHE_DIR, CARGO_HOME and the like). When the
/// desktop user sets one, its folder stands in for the default.
/// </summary>
internal static class RedirectedFolders
{
    /// <summary>
    /// The folder <paramref name="variable"/> names for the desktop user, or
    /// <paramref name="defaults"/> when it's unset. A value naming a drive
    /// root, a profile or another folder DeepPurge never deletes gives
    /// nothing, since the cache can't be told apart from what's around it.
    /// </summary>
    internal static IReadOnlyList<string> Resolve(string variable, params string[] defaults)
    {
        var redirected = UserContext.Current.EnvironmentFolder(variable);
        if (redirected == null) return defaults;
        if (SafetyGuard.IsPathSafeToDelete(redirected)) return new[] { redirected };
        Log.Warn($"{variable} points at a folder DeepPurge never cleans ({PrivacyRedactor.RedactPaths(redirected)}), so that cache is left out.");
        return Array.Empty<string>();
    }
}
