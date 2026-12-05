using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace SIV.App.Converters;

public sealed class HexToRadialGlowBrushConverter : IValueConverter
{
    private const int MaxCacheSize = 256;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, RadialGradientBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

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

        var brush = new RadialGradientBrush
        {
            Center = new Windows.Foundation.Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(90, color.R, color.G, color.B), Offset = 0.0 },
                new GradientStop { Color = Color.FromArgb(40, color.R, color.G, color.B), Offset = 0.6 },
                new GradientStop { Color = Color.FromArgb(0, color.R, color.G, color.B), Offset = 1.0 },
            }
        };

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
