using System.Globalization;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;
using SIV.Application.Interfaces;
using SIV.UI.Utilities;

namespace SIV.App.Converters;

public sealed class StringToImageSourceConverter : IValueConverter
{
    private const int MaxCacheEntries = 512;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> LruMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Key, BitmapImage Image)> LruList = new();

    internal static IIconCacheService? IconCache { get; set; }

    public static void ClearCache()
    {
        lock (CacheLock)
        {
            LruMap.Clear();
            LruList.Clear();
        }
    }

    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path))
            return null;

        var normalized = NormalizeFast(path);
        if (string.IsNullOrEmpty(normalized))
            return null;

        var decodeWidth = ResolveDecodePixelWidth(normalized, parameter);
        var cacheKey = decodeWidth > 0 ? $"{normalized}|{decodeWidth}" : normalized;

        lock (CacheLock)
        {
            if (LruMap.TryGetValue(cacheKey, out var existingNode))
            {
                LruList.Remove(existingNode);
                LruList.AddFirst(existingNode);
                return existingNode.Value.Image;
            }
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || !SteamIconUrl.IsAllowedSteamCdnUri(uri))
            return null;

        try
        {
            var cachedPath = IconCache?.GetCachedPath(normalized);
            var sourceUri = cachedPath is not null ? new Uri(cachedPath) : uri;
            if (cachedPath is null)
                IconCache?.QueueForCaching(normalized);

            var bitmap = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical
            };
            if (decodeWidth > 0)
                bitmap.DecodePixelWidth = decodeWidth;

            var capturedKey = cacheKey;
            var capturedUrl = normalized;
            var usedLocalCache = cachedPath is not null;
            bitmap.ImageFailed += (sender, _) =>
            {
                if (sender is BitmapImage failedBitmap)
                    EvictIfSame(capturedKey, failedBitmap);
                if (usedLocalCache)
                    IconCache?.InvalidateUrl(capturedUrl);
            };

            bitmap.UriSource = sourceUri;

            AddToCache(cacheKey, bitmap);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeFast(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && (trimmed.EndsWith("/256x256", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("/330x330", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("/720x420", StringComparison.OrdinalIgnoreCase))
            && SteamIconUrl.IsAllowedSteamCdnUrl(trimmed))
        {
            return trimmed;
        }

        return SteamIconUrl.Normalize(trimmed, "256x256");
    }

    private static int ResolveDecodePixelWidth(string normalizedUrl, object? parameter)
    {
        if (parameter is int intWidth && intWidth > 0)
            return intWidth;

        if (parameter is string str && int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return parsed;

        if (normalizedUrl.EndsWith("/256x256", StringComparison.OrdinalIgnoreCase))
            return 160;

        return 0;
    }

    private static void AddToCache(string key, BitmapImage image)
    {
        lock (CacheLock)
        {
            if (LruMap.TryGetValue(key, out var existing))
            {
                LruList.Remove(existing);
                LruMap.Remove(key);
            }

            var node = new LinkedListNode<(string Key, BitmapImage Image)>((key, image));
            LruList.AddFirst(node);
            LruMap[key] = node;

            while (LruMap.Count > MaxCacheEntries && LruList.Last is { } oldest)
            {
                LruList.RemoveLast();
                LruMap.Remove(oldest.Value.Key);
            }
        }
    }

    private static void EvictIfSame(string key, BitmapImage image)
    {
        lock (CacheLock)
        {
            if (LruMap.TryGetValue(key, out var node) && ReferenceEquals(node.Value.Image, image))
            {
                LruList.Remove(node);
                LruMap.Remove(key);
            }
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
