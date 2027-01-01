namespace DeepPurge.Core.App;

/// <summary>
/// DeepPurgeCli's argument parser.
///
/// Rules:
///   - <c>--flag</c>            : boolean flag, stored in <see cref="Flags"/>.
///   - <c>--option value</c>    : name/value, stored in <see cref="Options"/>.
///   - <c>--option=value</c>    : same, single-token form.
///   - anything else            : positional, stored in <see cref="Positional"/>.
///
/// Anything it doesn't know lands in <see cref="Errors"/> and the CLI exits 2,
/// so a mistyped <c>--dry-run</c> can never run a real delete.
/// </summary>
public sealed class ParsedArgs
{
    public List<string> Positional { get; } = new();
    public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Options { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Unknown options, flags given a value and options missing one.</summary>
    public List<string> Errors { get; } = new();

    /// <summary>Options that take a value. Add new ones here with the command that reads them.</summary>
    internal static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "freq", "time", "day", "args", "export", "format", "program", "timeout",
        "keep-cookies", "date", "operation", "min-age", "path", "output",
        "remove", "rollback", "component", "reference-folder",
    };

    /// <summary>Boolean flags. Add new ones here with the command that reads them.</summary>
    internal static readonly HashSet<string> KnownFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "check-only", "clear", "delete", "dirs", "dry-run", "enable", "force", "include-rollback", "json",
        "legacy", "list", "old", "permanent", "preview", "recycle", "registry-only", "remnants",
        "secure", "silent", "uninstall",
    };

    public bool HasFlag(string name) => Flags.Contains(name);
    public string? GetOption(string name) => Options.TryGetValue(name, out var v) ? v : null;

    public static ParsedArgs From(string[] argv)
    {
        var result = new ParsedArgs();
        for (int i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (!a.StartsWith("--", StringComparison.Ordinal) || a.Length == 2)
            {
                result.Positional.Add(a);
                continue;
            }

            var raw = a[2..];
            int eq = raw.IndexOf('=');
            if (eq >= 0)
            {
                var name = raw[..eq];
                if (ValueOptions.Contains(name)) result.Options[name] = raw[(eq + 1)..];
                else if (KnownFlags.Contains(name)) result.Errors.Add($"--{name} doesn't take a value.");
                else result.Errors.Add($"Unknown option --{name}.");
                continue;
            }

            if (ValueOptions.Contains(raw))
            {
                if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal))
                    result.Options[raw] = argv[++i];
                else
                    result.Errors.Add($"--{raw} needs a value. Use --{raw}=<value> when the value starts with --.");
            }
            else if (KnownFlags.Contains(raw))
            {
                result.Flags.Add(raw);
            }
            else
            {
                result.Errors.Add($"Unknown option --{raw}.");
            }
        }
        return result;
    }
}
