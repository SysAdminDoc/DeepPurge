using System.Globalization;
using System.Windows.Data;

namespace DeepPurge.App.Converters;

/// <summary>Format a byte count as a human-readable "1.2 MB" string.</summary>
public class BytesToSizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        long bytes = value switch
        {
            long  l => l,
            int   i => i,
            double d => (long)d,
            _ => 0,
        };
        if (bytes <= 0) return "";
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double b = bytes; int i2 = 0;
        while (b >= 1024 && i2 < u.Length - 1) { b /= 1024; i2++; }
        return $"{b:F1} {u[i2]}";
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A full path shown as its file name ("deletions-2027-01-02.jsonl").</summary>
public class FileNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string path && path.Length > 0 ? System.IO.Path.GetFileName(path) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A stored outcome code read as words ("PermanentlyDeleted" becomes "Permanently deleted").</summary>
public class OutcomeTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string code || code.Length == 0) return "";
        var words = System.Text.RegularExpressions.Regex.Replace(code, "(?<=[a-z])(?=[A-Z])", " ");
        return words[..1] + words[1..].ToLowerInvariant();
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// A UTC timestamp shown in local time with its offset ("2027-01-01 17:05 -05:00").
/// A value whose Kind is Unspecified is read as UTC, since the stores write UTC.
/// </summary>
public class UtcToLocalTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        DateTimeOffset local;
        switch (value)
        {
            case DateTimeOffset offset:
                local = offset.ToLocalTime();
                break;
            case DateTime time:
                var utc = time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);
                local = new DateTimeOffset(utc).ToLocalTime();
                break;
            default:
                return "";
        }
        var offsetText = local.Offset < TimeSpan.Zero ? $"-{local.Offset:hh\\:mm}" : $"+{local.Offset:hh\\:mm}";
        return $"{local:yyyy-MM-dd HH:mm} {offsetText}";
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>"OLD" for true, empty for false — badge column on Drivers.</summary>
public class BoolToOldBadgeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => (value is bool b && b) ? "OLD" : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Join a list of file paths into a newline-separated string for display.</summary>
public class PathListJoinConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is System.Collections.IEnumerable e)
        {
            var list = e.Cast<object>().Select(o => o?.ToString() ?? "").ToList();
            return string.Join("  |  ", list);
        }
        return value?.ToString() ?? "";
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
