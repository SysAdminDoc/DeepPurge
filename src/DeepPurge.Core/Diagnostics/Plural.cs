using System.Globalization;

namespace DeepPurge.Core.Diagnostics;

/// <summary>
/// Counted nouns for user-facing text, so status lines read "1 file" and
/// "3 files" instead of "3 file(s)". Counts get the reader's thousands
/// separator, so a big scan reads "12,796 files".
/// </summary>
public static class Plural
{
    public static string Of(long count, string singular, string? plural = null)
        => $"{count.ToString("N0", CultureInfo.CurrentCulture)} {(count == 1 ? singular : plural ?? singular + "s")}";
}
