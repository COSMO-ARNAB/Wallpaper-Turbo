using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;

namespace WallpaperTurbo.UI.Converters;

public sealed partial class DashboardTitleConverter : IValueConverter
{
    [GeneratedRegex(@"[._ -]\d{3,5}[x×]\d{3,5}$", RegexOptions.IgnoreCase)]
    private static partial Regex ResolutionSuffix();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string title) return string.Empty;

        var name = ResolutionSuffix().Replace(title, "");
        if (name.Contains(' ') || (!name.Contains('-') && !name.Contains('_'))) return name;
        return culture.TextInfo.ToTitleCase(name.Replace('-', ' ').Replace('_', ' '));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
