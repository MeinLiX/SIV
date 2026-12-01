using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using System.Globalization;
using Windows.UI;

namespace SIV.App.Converters;

public sealed class HexStringToBrushConverter : IValueConverter
{
    private const int MaxCacheSize = 256;
    private static readonly Dictionary<string, SolidColorBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not string hex || string.IsNullOrWhiteSpace(hex))
            return null;

        var key = hex.Trim().TrimStart('#');
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        SolidColorBrush? brush = null;
        if (key.Length == 6
            && byte.TryParse(key.AsSpan(0, 2), NumberStyles.HexNumber, null, out var r)
            && byte.TryParse(key.AsSpan(2, 2), NumberStyles.HexNumber, null, out var g)
            && byte.TryParse(key.AsSpan(4, 2), NumberStyles.HexNumber, null, out var b))
        {
            brush = new SolidColorBrush(Color.FromArgb(255, r, g, b));
        }
        else if (key.Length == 8
            && byte.TryParse(key.AsSpan(0, 2), NumberStyles.HexNumber, null, out var a2)
            && byte.TryParse(key.AsSpan(2, 2), NumberStyles.HexNumber, null, out var r2)
            && byte.TryParse(key.AsSpan(4, 2), NumberStyles.HexNumber, null, out var g2)
            && byte.TryParse(key.AsSpan(6, 2), NumberStyles.HexNumber, null, out var b2))
        {
            brush = new SolidColorBrush(Color.FromArgb(a2, r2, g2, b2));
        }

        if (brush is not null)
        {
            if (Cache.Count >= MaxCacheSize)
                Cache.Clear();
            Cache[key] = brush;
        }

        return brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
