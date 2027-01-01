using DeepPurge.Core.App;

namespace DeepPurge.Core.Execution;

/// <summary>
/// Works out which program a registered command line would run, the way
/// <c>CreateProcess</c> reads an unquoted path: each longer space-separated
/// prefix is tried, with and without <c>.exe</c>, and a bare name is looked
/// up in System32, Windows, PATH and App Paths. Only for deciding whether a
/// command's target still exists; launching goes through
/// <see cref="WindowsExecutableResolver"/>, which never searches.
/// </summary>
public static class CommandTargetResolver
{
    /// <summary>The program the command runs, or null when nothing on disk matches.</summary>
    public static string? Resolve(string command, Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        if (string.IsNullOrWhiteSpace(command)) return null;

        var text = command.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            var quoted = end > 0 ? text[1..end] : text[1..];
            return ResolvePath(UserContext.Current.ExpandVariables(quoted), fileExists);
        }

        var expanded = UserContext.Current.ExpandVariables(text);
        var start = 0;
        while (true)
        {
            var space = expanded.IndexOf(' ', start);
            var candidate = space < 0 ? expanded : expanded[..space];
            if (ResolvePath(candidate, fileExists) is { } found) return found;
            if (space < 0) return null;
            start = space + 1;
        }
    }

    /// <summary>The program part of a command as written (quoted path or first word).</summary>
    public static string WrittenTarget(string command)
    {
        var text = (command ?? "").Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 0 ? text[1..end] : text[1..];
        }
        var space = text.IndexOf(' ');
        return space > 0 ? text[..space] : text;
    }

    private static string? ResolvePath(string path, Func<string, bool> fileExists)
    {
        path = path.Trim();
        if (path.Length == 0 || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;

        var names = Path.HasExtension(path) ? new[] { path } : new[] { path, path + ".exe" };
        foreach (var name in names)
        {
            if (Path.IsPathFullyQualified(name))
            {
                if (fileExists(name)) return name;
                continue;
            }
            if (name.Contains('\\') || name.Contains('/')) continue;

            foreach (var dir in SearchFolders())
            {
                try
                {
                    var candidate = Path.Combine(dir, name);
                    if (fileExists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
            if (AppPathTarget(name) is { } registered && fileExists(registered)) return registered;
        }
        return null;
    }

    private static IEnumerable<string> SearchFolders()
    {
        yield return Environment.SystemDirectory;
        yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var expanded = Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"'));
            if (Path.IsPathFullyQualified(expanded)) yield return expanded;
        }
    }

    private static string? AppPathTarget(string exeName)
    {
        const string appPaths = @"Software\Microsoft\Windows\CurrentVersion\App Paths\";
        foreach (var hive in new[] { global::Microsoft.Win32.Registry.LocalMachine, UserContext.Current.Hive })
        {
            try
            {
                using var key = hive.OpenSubKey(appPaths + exeName);
                var value = key?.GetValue(null)?.ToString()?.Trim().Trim('"');
                if (!string.IsNullOrEmpty(value)) return Environment.ExpandEnvironmentVariables(value);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }
}
