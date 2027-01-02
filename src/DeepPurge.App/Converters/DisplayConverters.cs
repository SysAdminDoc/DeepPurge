using System.Globalization;
using System.Windows.Data;

namespace DeepPurge.App.Converters;

/// <summary>
/// Shows a bool as words instead of "True"/"False". The parameter holds both labels,
/// true first: <c>ConverterParameter='Enabled|Disabled'</c>. Anything that isn't a bool
/// shows as empty.
/// </summary>
public class BoolToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not bool flag) return "";
        var labels = (parameter as string ?? "Yes|No").Split('|');
        var whenTrue = labels[0];
        var whenFalse = labels.Length > 1 ? labels[1] : "";
        return flag ? whenTrue : whenFalse;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// Shows a count with its noun: <c>ConverterParameter='hit|hits'</c> gives "1 hit" and
/// "3 hits". A value that isn't a number shows as empty.
/// </summary>
public class CountToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        long? count = value switch
        {
            int i => i,
            long l => l,
            _ => null,
        };
        if (count is null) return "";
        var nouns = (parameter as string ?? "item|items").Split('|');
        return DeepPurge.Core.Diagnostics.Plural.Of(count.Value, nouns[0], nouns.Length > 1 ? nouns[1] : null);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
