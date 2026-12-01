using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using System.Globalization;
using Windows.UI;

namespace SIV.App.Converters;

public sealed class HexToRadialGlowBrushConverter : IValueConverter
{
    private const int MaxCacheSize = 256;
    private static readonly Dictionary<string, RadialGradientBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not string hex || string.IsNullOrWhiteSpace(hex))
            return null;

        var key = hex.Trim().TrimStart('#');
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        if (!TryParseHexRgb(key, out var r, out var g, out var b))
            return null;

        var brush = new RadialGradientBrush
        {
            Center = new Windows.Foundation.Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(90, r, g, b), Offset = 0.0 },
                new GradientStop { Color = Color.FromArgb(40, r, g, b), Offset = 0.6 },
                new GradientStop { Color = Color.FromArgb(0, r, g, b), Offset = 1.0 },
            }
        };

        if (Cache.Count >= MaxCacheSize)
            Cache.Clear();
        Cache[key] = brush;

        return brush;
    }

    private static bool TryParseHexRgb(string hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;

        if (hex.Length == 6)
            return byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, null, out r)
                && byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, null, out g)
                && byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, null, out b);

        if (hex.Length == 8)
            return byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, null, out r)
                && byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, null, out g)
                && byte.TryParse(hex.AsSpan(6, 2), NumberStyles.HexNumber, null, out b);

        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
