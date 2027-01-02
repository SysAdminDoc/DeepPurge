using System.Text;
using System.Text.RegularExpressions;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Models;

namespace DeepPurge.Core.Packages;

/// <summary>An uninstaller found in a folder that Windows has no entry for.</summary>
public sealed record LocalUninstaller(string ExePath, string Kind)
{
    public string Folder => Path.GetDirectoryName(ExePath) ?? "";
}

/// <summary>
/// Some programs, often games, ship an Inno Setup or NSIS uninstaller in
/// their folder without registering it with Windows. This finds one in a
/// folder the user picks, so the program's own uninstaller runs before
/// anything deletes the folder.
/// </summary>
public static partial class LocalUninstallerFinder
{
    private const long NsisProbeBytes = 4 * 1024 * 1024;

    [GeneratedRegex(@"^unins\d{3}\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InnoName();

    /// <summary>Uninstallers in <paramref name="folder"/> and its direct subfolders, Inno Setup first.</summary>
    public static IReadOnlyList<LocalUninstaller> Find(string folder)
    {
        var found = new List<LocalUninstaller>();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return found;
        var folders = new List<string> { folder };
        try { folders.AddRange(Directory.EnumerateDirectories(folder).Take(200)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"Uninstaller search in {folder}: {ex.Message}"); }

        foreach (var dir in folders)
        {
            IEnumerable<string> exes;
            try { exes = Directory.EnumerateFiles(dir, "*.exe").ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var exe in exes)
            {
                var name = Path.GetFileName(exe);
                if ((File.GetAttributes(exe) & FileAttributes.ReparsePoint) != 0) continue;
                if (InnoName().IsMatch(name) && File.Exists(Path.ChangeExtension(exe, ".dat")))
                    found.Add(new LocalUninstaller(exe, "Inno Setup"));
                else if (name.Equals("uninst.exe", StringComparison.OrdinalIgnoreCase) ||
                         (name.Equals("uninstall.exe", StringComparison.OrdinalIgnoreCase) && LooksLikeNsis(exe)))
                    found.Add(new LocalUninstaller(exe, "NSIS"));
            }
        }
        return found.OrderBy(u => u.Kind == "Inno Setup" ? 0 : 1).ThenBy(u => u.ExePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>NSIS uninstallers carry the "NullsoftInst" marker in their data.</summary>
    private static bool LooksLikeNsis(string exe)
    {
        try
        {
            using var stream = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[(int)Math.Min(stream.Length, NsisProbeBytes)];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return buffer.AsSpan(0, read).IndexOf(Encoding.ASCII.GetBytes("NullsoftInst")) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The entry an unregistered uninstaller runs as. One in the desktop
    /// user's profile runs as that user, like a per-user install would.
    /// Its folder goes through the same shared-folder guard as any other
    /// uninstaller before it starts.
    /// </summary>
    public static InstalledProgram AsProgram(LocalUninstaller uninstaller)
    {
        var folder = uninstaller.Folder;
        var profile = UserContext.Current.ProfilePath;
        var perUser = !string.IsNullOrEmpty(profile) &&
                      folder.StartsWith(Path.TrimEndingDirectorySeparator(profile) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return new InstalledProgram
        {
            DisplayName = $"{Path.GetFileName(folder)} (unregistered {uninstaller.Kind} uninstaller)",
            InstallLocation = folder,
            UninstallString = $"\"{uninstaller.ExePath}\"",
            Publisher = "Unknown",
            Source = perUser ? RegistrySource.HKCU_Uninstall : RegistrySource.HKLM_Uninstall,
            OwnerSid = perUser ? UserIdentity.RealUserSid : "",
        };
    }
}
