namespace DeepPurge.Core.Export;

/// <summary>
/// Text for one quoted CSV cell. Program names, publishers and paths come
/// from the registry and the disk, so anyone who can write an Uninstall
/// entry controls them. A cell that starts with a formula character is
/// prefixed with an apostrophe so Excel and LibreOffice show it as text
/// instead of running it (OWASP, "CSV Injection").
/// </summary>
internal static class CsvCell
{
    public static string Escape(string? value)
    {
        var text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            text = "'" + text;
        return text.Replace("\"", "\"\"");
    }
}
