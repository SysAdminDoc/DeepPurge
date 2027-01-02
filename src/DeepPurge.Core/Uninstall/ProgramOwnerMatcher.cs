using DeepPurge.Core.Execution;
using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Uninstall;

/// <summary>Which installed program, or Windows app, a path belongs to.</summary>
public sealed record ProgramOwner(string DisplayName, InstalledProgram? Program);

/// <summary>
/// Maps an executable to the installed program whose folder holds it: its
/// InstallLocation or its uninstaller's folder, on a folder boundary, or an
/// AppX package under WindowsApps. Shared folders never name an owner: a
/// drive root, a known folder, Common Files, the Windows folder, a folder two
/// programs claim, or a publisher root that holds another program's folder.
/// </summary>
public sealed class ProgramOwnerMatcher
{
    private readonly List<(string Folder, InstalledProgram Program)> _folders;
    private readonly string _windowsApps;

    public ProgramOwnerMatcher(IEnumerable<InstalledProgram> programs)
        : this(programs, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"))
    {
    }

    internal ProgramOwnerMatcher(IEnumerable<InstalledProgram> programs, string windowsAppsFolder)
    {
        _windowsApps = Path.TrimEndingDirectorySeparator(windowsAppsFolder);

        var claims = new Dictionary<string, HashSet<InstalledProgram>>(StringComparer.OrdinalIgnoreCase);
        foreach (var program in programs)
        {
            foreach (var folder in CandidateFolders(program))
            {
                if (!claims.TryGetValue(folder, out var owners))
                    claims[folder] = owners = new HashSet<InstalledProgram>(ReferenceEqualityComparer.Instance);
                owners.Add(program);
            }
        }

        // A folder holding another program's folder is a publisher or suite
        // root, so nothing in it is attributed to one program.
        _folders = claims
            .Where(c => c.Value.Count == 1)
            .Where(c =>
            {
                var owner = c.Value.First();
                return !claims.Any(other =>
                    other.Key.StartsWith(c.Key + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    other.Value.Any(p => !ReferenceEquals(p, owner)));
            })
            .Select(c => (c.Key, c.Value.First()))
            .OrderByDescending(c => c.Key.Length)
            .ToList();
    }

    /// <summary>The owner of a command line's or image path's executable, or null.</summary>
    public ProgramOwner? OwnerOf(string? commandOrPath)
    {
        var exe = CommandImage.ExecutableOf(commandOrPath);
        if (exe.Length == 0) return null;

        foreach (var (folder, program) in _folders)
        {
            if (exe.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return new ProgramOwner(program.DisplayName, program);
        }

        var appsPrefix = _windowsApps + Path.DirectorySeparatorChar;
        if (exe.StartsWith(appsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var packageFolder = exe[appsPrefix.Length..].Split(Path.DirectorySeparatorChar)[0];
            var name = packageFolder.Split('_')[0];
            if (name.Length > 0) return new ProgramOwner($"{name} (Windows app)", null);
        }
        return null;
    }

    private static IEnumerable<string> CandidateFolders(InstalledProgram program)
    {
        if (UninstallLaunchPolicy.TryNormalizeFolder(program.InstallLocation, out var install) && IsOwnFolder(install))
            yield return install;

        var uninstaller = program.UninstallerExecutablePath;
        if (!string.IsNullOrWhiteSpace(uninstaller) &&
            UninstallLaunchPolicy.TryNormalizeFolder(Path.GetDirectoryName(uninstaller), out var uninstallerFolder) &&
            !uninstallerFolder.Equals(install, StringComparison.OrdinalIgnoreCase) &&
            (install.Length == 0 ||
             !uninstallerFolder.StartsWith(install + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) &&
            IsOwnFolder(uninstallerFolder))
            yield return uninstallerFolder;
    }

    private static readonly string[] SharedRoots =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
    };

    private static bool IsOwnFolder(string folder)
    {
        if (string.Equals(Path.GetPathRoot(folder), folder, StringComparison.OrdinalIgnoreCase) ||
            KnownFolders.IsKnownFolder(folder))
            return false;
        foreach (var root in SharedRoots)
        {
            if (string.IsNullOrEmpty(root)) continue;
            var trimmed = Path.TrimEndingDirectorySeparator(root);
            if (folder.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                folder.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
