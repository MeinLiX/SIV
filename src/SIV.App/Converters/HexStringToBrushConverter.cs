using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace SIV.App.Converters;

public sealed class HexStringToBrushConverter : IValueConverter
{
    private const int MaxCacheSize = 256;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, SolidColorBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not string hex || !HexColorParser.TryNormalizeKey(hex, out var key))
            return null;

        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var cached))
                return cached;
        }

        if (!HexColorParser.TryParse(key, out var color))
            return null;

        var brush = new SolidColorBrush(color);

        lock (CacheLock)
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
