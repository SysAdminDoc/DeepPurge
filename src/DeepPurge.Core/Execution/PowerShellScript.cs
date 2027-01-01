using System.Text;

namespace DeepPurge.Core.Execution;

/// <summary>
/// Builds Windows PowerShell commands whose output DeepPurge reads back.
/// powershell.exe writes redirected output in the console's OEM code page
/// and best-fits what that page lacks, so a curly quote in a task
/// description arrives as a plain <c>"</c> that ends the JSON string early
/// and every other non-ASCII name arrives mangled. The script switches the
/// console to UTF-8 before it runs, and the reader decodes UTF-8.
/// </summary>
public static class PowerShellScript
{
    public const string Utf8OutputPrefix =
        "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); ";

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static ExternalProcessCommand Command(string script, TimeSpan timeout)
        => new("powershell.exe")
        {
            Arguments = new[] { "-NoProfile", "-Command", Utf8OutputPrefix + script },
            Timeout = timeout,
            OutputLimitChars = 4 * 1024 * 1024,
            ErrorLimitChars = 64 * 1024,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
}
