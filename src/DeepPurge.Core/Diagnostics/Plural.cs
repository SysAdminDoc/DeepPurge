namespace DeepPurge.Core.Diagnostics;

/// <summary>
/// Counted nouns for user-facing text, so status lines read "1 file" and
/// "3 files" instead of "3 file(s)".
/// </summary>
public static class Plural
{
    public static string Of(long count, string singular, string? plural = null)
        => $"{count} {(count == 1 ? singular : plural ?? singular + "s")}";
}
