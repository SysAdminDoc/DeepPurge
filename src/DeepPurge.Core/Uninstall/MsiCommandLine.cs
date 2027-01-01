using System.Text.RegularExpressions;

namespace DeepPurge.Core.Uninstall;

/// <summary>
/// A registered uninstall command that runs Windows Installer, in any of the
/// forms seen in the wild: <c>MsiExec.exe /I{GUID}</c>, <c>msiexec /x {GUID}</c>,
/// <c>C:\Windows\System32\MsiExec.exe /X{GUID}</c> and the quoted full path.
/// Only the executable's file name decides, so a folder that merely has
/// "msiexec" in its name is not mistaken for Windows Installer.
/// </summary>
internal sealed partial record MsiCommandLine(string ExecutableText, string Arguments)
{
    [GeneratedRegex(@"(?i)^(?<exe>(?:[A-Z]:\\[^\s""<>|]*\\)?msiexec(?:\.exe)?)(?=$|[\s/])")]
    private static partial Regex UnquotedExecutable();

    [GeneratedRegex(@"(?i)(?<=^|\s)[/-](?<action>[IX])\s*(?<code>\{[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\})")]
    private static partial Regex ProductToken();

    /// <summary>The product code from the first <c>/I{GUID}</c> or <c>/X{GUID}</c> token.</summary>
    internal string? ProductCode
        => ProductToken().Match(Arguments) is { Success: true } m ? m.Groups["code"].Value : null;

    internal static bool TryParse(string? command, out MsiCommandLine msi)
    {
        msi = null!;
        if (string.IsNullOrWhiteSpace(command)) return false;
        var text = command.Trim();

        string executableText, executablePath, rest;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end < 0) return false;
            executablePath = text[1..end];
            executableText = text[..(end + 1)];
            rest = text[(end + 1)..];
        }
        else
        {
            var match = UnquotedExecutable().Match(text);
            if (!match.Success) return false;
            executablePath = executableText = match.Groups["exe"].Value;
            rest = text[match.Length..];
        }

        var name = Path.GetFileName(executablePath);
        if (!name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("msiexec", StringComparison.OrdinalIgnoreCase))
            return false;
        if (executablePath.Contains('\\') && !Path.IsPathFullyQualified(executablePath)) return false;

        msi = new MsiCommandLine(executableText, rest.Trim());
        return true;
    }

    /// <summary>
    /// The same command with only its product-code token turned into an
    /// uninstall (<c>/I{GUID}</c> becomes <c>/X{GUID}</c>). Every other
    /// argument, and any other "/I" in a property value, is left alone.
    /// </summary>
    internal MsiCommandLine ToUninstall()
        => this with { Arguments = ProductToken().Replace(Arguments, m => "/X" + m.Groups["code"].Value, 1) };

    public override string ToString()
        => Arguments.Length == 0 ? ExecutableText : $"{ExecutableText} {Arguments}";
}
