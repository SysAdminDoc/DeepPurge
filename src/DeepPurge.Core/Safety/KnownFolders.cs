using System.Text.RegularExpressions;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using Microsoft.Win32;

namespace DeepPurge.Core.Safety;

/// <summary>
/// Folders that hold other things and must never be deleted as a whole:
/// the desktop user's Desktop, Downloads, Documents and the other shell
/// folders (read from that user's hive, so OneDrive redirection counts),
/// the process user's copies, the Public folders, the AppData roots and
/// the Program Files / ProgramData roots. Files and subfolders inside them
/// are still deletable; only the folder itself is refused.
/// </summary>
internal static class KnownFolders
{
    private const string ShellFoldersKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
    internal const string DownloadsValueName = "{374DE290-123F-4565-9164-39C4925E467B}";

    private static readonly (string ValueName, string DefaultName)[] ShellFolders =
    {
        ("Desktop", "Desktop"),
        ("Personal", "Documents"),
        (DownloadsValueName, "Downloads"),
        ("My Pictures", "Pictures"),
        ("My Music", "Music"),
        ("My Video", "Videos"),
        ("Favorites", "Favorites"),
        ("{4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4}", "Saved Games"),
        ("{56784854-C6CB-462B-8169-88E350ACB882}", "Contacts"),
        ("{BFB9D5E0-C6A9-404C-B2B2-AE6DB6AF4968}", "Links"),
        ("{7D1D3A04-DEBB-4115-95CF-2F29DA2920DA}", "Searches"),
        ("{31C0DD25-9439-4F12-BF41-7FF4EDA38722}", "3D Objects"),
    };

    private static readonly Environment.SpecialFolder[] SpecialFolders =
    {
        Environment.SpecialFolder.Desktop,
        Environment.SpecialFolder.DesktopDirectory,
        Environment.SpecialFolder.MyDocuments,
        Environment.SpecialFolder.MyPictures,
        Environment.SpecialFolder.MyMusic,
        Environment.SpecialFolder.MyVideos,
        Environment.SpecialFolder.Favorites,
        Environment.SpecialFolder.ApplicationData,
        Environment.SpecialFolder.LocalApplicationData,
        Environment.SpecialFolder.StartMenu,
        Environment.SpecialFolder.Programs,
        Environment.SpecialFolder.Startup,
        Environment.SpecialFolder.SendTo,
        Environment.SpecialFolder.Templates,
        Environment.SpecialFolder.CommonDesktopDirectory,
        Environment.SpecialFolder.CommonDocuments,
        Environment.SpecialFolder.CommonMusic,
        Environment.SpecialFolder.CommonPictures,
        Environment.SpecialFolder.CommonVideos,
        Environment.SpecialFolder.CommonStartMenu,
        Environment.SpecialFolder.CommonPrograms,
        Environment.SpecialFolder.CommonStartup,
        Environment.SpecialFolder.CommonTemplates,
        Environment.SpecialFolder.CommonApplicationData,
        Environment.SpecialFolder.ProgramFiles,
        Environment.SpecialFolder.ProgramFilesX86,
        Environment.SpecialFolder.CommonProgramFiles,
        Environment.SpecialFolder.CommonProgramFilesX86,
    };

    private static readonly string[] OneDriveVariables = { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" };

    private static readonly Lazy<HashSet<string>> _all = new(ResolveAll);

    /// <summary>True when <paramref name="normalizedPath"/> is one of the known folders itself.</summary>
    public static bool IsKnownFolder(string normalizedPath) => _all.Value.Contains(normalizedPath);

    public static string RealDesktop => ResolveRealShellFolder("Desktop", "Desktop");
    public static string RealDownloads => ResolveRealShellFolder(DownloadsValueName, "Downloads");

    private static string RealProfile
    {
        get
        {
            var profile = UserIdentity.RealProfilePath;
            return string.IsNullOrWhiteSpace(profile)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : profile;
        }
    }

    internal static string ResolveRealShellFolder(string valueName, string defaultName)
    {
        var profile = RealProfile;
        try
        {
            using var key = UserIdentity.OpenRealUserHive(ShellFoldersKey);
            if (key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string raw &&
                !string.IsNullOrWhiteSpace(raw))
            {
                var withProfile = Regex.Replace(
                    raw,
                    Regex.Escape("%USERPROFILE%"),
                    profile.Replace("$", "$$"),
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                var expanded = Environment.ExpandEnvironmentVariables(withProfile);
                if (Path.IsPathFullyQualified(expanded)) return expanded;
            }
        }
        catch (Exception ex) { Log.Warn($"Known folder lookup failed for '{valueName}': {ex.Message}"); }

        return Path.Combine(profile, defaultName);
    }

    private static HashSet<string> ResolveAll()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
            try { set.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))); }
            catch { /* malformed shell folder value */ }
        }

        var realProfile = RealProfile;
        foreach (var (valueName, defaultName) in ShellFolders)
        {
            Add(ResolveRealShellFolder(valueName, defaultName));
            Add(Path.Combine(realProfile, defaultName));
        }
        Add(Path.Combine(realProfile, "AppData"));
        Add(Path.Combine(realProfile, "AppData", "Roaming"));
        Add(Path.Combine(realProfile, "AppData", "Local"));
        Add(Path.Combine(realProfile, "AppData", "LocalLow"));

        var processProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var (_, defaultName) in ShellFolders)
            Add(Path.Combine(processProfile, defaultName));
        Add(Path.Combine(processProfile, "AppData", "LocalLow"));

        foreach (var folder in SpecialFolders)
            Add(Environment.GetFolderPath(folder));

        var commonDocuments = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
        var publicRoot = string.IsNullOrEmpty(commonDocuments) ? null : Path.GetDirectoryName(commonDocuments);
        if (publicRoot != null) Add(Path.Combine(publicRoot, "Downloads"));

        foreach (var name in OneDriveVariables)
        {
            Add(Environment.GetEnvironmentVariable(name));
            try
            {
                using var env = UserIdentity.OpenRealUserHive("Environment");
                Add(env?.GetValue(name) as string);
            }
            catch { /* the real user's hive isn't readable */ }
        }

        return set;
    }
}
