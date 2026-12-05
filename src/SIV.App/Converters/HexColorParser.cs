using System.Globalization;
using Windows.UI;

namespace SIV.App.Converters;

internal static class HexColorParser
{
    public static bool TryNormalizeKey(string? hex, out string key)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            key = string.Empty;
            return false;
        }

        key = hex.Trim().TrimStart('#');
        return key.Length is 6 or 8;
    }

    public static bool TryParse(string key, out Color color)
    {
        if (key.Length == 6
            && byte.TryParse(key.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            && byte.TryParse(key.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            && byte.TryParse(key.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            color = Color.FromArgb(255, r, g, b);
            return true;
        }

        if (key.Length == 8
            && byte.TryParse(key.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a2)
            && byte.TryParse(key.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r2)
            && byte.TryParse(key.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g2)
            && byte.TryParse(key.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b2))
        {
            color = Color.FromArgb(a2, r2, g2, b2);
            return true;
        }

        color = default;
        return false;
    }
}
