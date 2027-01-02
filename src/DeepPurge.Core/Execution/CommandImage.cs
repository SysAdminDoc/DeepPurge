namespace DeepPurge.Core.Execution;

/// <summary>
/// The executable a command line or service ImagePath runs, as a full path.
/// </summary>
public static class CommandImage
{
    /// <summary>
    /// Handles a quoted path with arguments, an unquoted path with spaces
    /// (cut after the first .exe, .sys or .dll), and the \??\, \SystemRoot\
    /// and System32\drivers forms drivers use. Returns empty when no full
    /// path can be read.
    /// </summary>
    public static string ExecutableOf(string? commandLine)
    {
        var text = Environment.ExpandEnvironmentVariables((commandLine ?? "").Trim());
        if (text.Length == 0) return string.Empty;

        string candidate;
        if (text[0] == '"')
        {
            var close = text.IndexOf('"', 1);
            candidate = close > 1 ? text[1..close] : text.Trim('"');
        }
        else
        {
            var match = Regex.Match(text, @"^.*?\.(?:exe|sys|dll)(?=\s|,|$)", RegexOptions.IgnoreCase);
            candidate = match.Success ? match.Value : text.Split(' ', 2)[0];
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (candidate.StartsWith(@"\??\", StringComparison.Ordinal)) candidate = candidate[4..];
        if (candidate.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            candidate = Path.Combine(windows, candidate[@"\SystemRoot\".Length..]);
        else if (candidate.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase) ||
                 candidate.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase))
            candidate = Path.Combine(windows, candidate);

        try { return Path.IsPathFullyQualified(candidate) ? Path.GetFullPath(candidate) : string.Empty; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return string.Empty; }
    }
}
