using System.Text.RegularExpressions;

namespace SIV.UI.Utilities;

public static partial class SteamIconUrl
{
    private const string EconomyImageBase = "https://community.fastly.steamstatic.com/economy/image/";

    public static bool IsAllowedSteamCdnUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && IsAllowedSteamCdnUri(uri);
    }

    public static bool IsAllowedSteamCdnUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        return IsAllowedSteamCdnHost(uri.Host);
    }

    private static bool IsAllowedSteamCdnHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (host.Equals("steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase))
            return true;

        const string steamStaticSuffix = ".steamstatic.com";
        if (host.EndsWith(steamStaticSuffix, StringComparison.OrdinalIgnoreCase)
            && host.Length > steamStaticSuffix.Length
            && !host.StartsWith('.')
            && !host.Contains("..", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    public static string Normalize(string? value, string size)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();

        foreach (var c in trimmed)
        {
            if (char.IsControl(c))
                return string.Empty;
        }

        if (trimmed.StartsWith("econ/", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
            return NormalizeAbsolute(absoluteUri, size);

        // Relative economy image hash — reject traversal, scheme/query/fragment injection, or whitespace.
        if (trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.IndexOfAny(['\\', '?', '#', ' ', '\t']) >= 0)
        {
            return string.Empty;
        }

        return $"{EconomyImageBase}{trimmed}/{size}";
    }

    private static string NormalizeAbsolute(Uri uri, string size)
    {
        if (!IsAllowedSteamCdnUri(uri))
            return string.Empty;

        var absolute = uri.AbsoluteUri.TrimEnd('/');

        if (!absolute.Contains("/economy/image/", StringComparison.OrdinalIgnoreCase))
            return absolute;

        if (SteamImageSizeRegex().IsMatch(uri.AbsolutePath))
            return absolute;

        return $"{absolute}/{size}";
    }

    [GeneratedRegex(@"/\d+f?x\d+f?/?$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex SteamImageSizeRegex();
}
