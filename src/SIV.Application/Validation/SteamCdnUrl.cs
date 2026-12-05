using System.Text.RegularExpressions;

namespace SIV.Application.Validation;

/// <summary>
/// Canonical HTTPS allowlist and normalizer for official Steam CDN icon/avatar URLs.
/// </summary>
public static partial class SteamCdnUrl
{
    private const string EconomyImageBase = "https://community.fastly.steamstatic.com/economy/image/";
    private const string SteamStaticSuffix = ".steamstatic.com";

    public static bool IsAllowed(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && IsAllowed(uri);
    }

    public static bool IsAllowed(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        return IsAllowedHost(uri.Host);
    }

    public static bool TryValidate(string? url, out Uri? validatedUri)
    {
        validatedUri = null;
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || !IsAllowed(uri))
            return false;

        validatedUri = uri;
        return true;
    }

    public static bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (host.Equals("steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase))
            return true;

        return host.EndsWith(SteamStaticSuffix, StringComparison.OrdinalIgnoreCase)
            && host.Length > SteamStaticSuffix.Length
            && !host.StartsWith('.')
            && !host.Contains("..", StringComparison.Ordinal);
    }

    public static string NormalizeIconUrl(string? value, string size)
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
        if (!IsAllowed(uri))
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
