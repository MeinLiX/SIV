using SIV.Application.Validation;

namespace SIV.UI.Utilities;

public static class SteamIconUrl
{
    public static bool IsAllowedSteamCdnUrl(string? url)
        => SteamCdnUrl.IsAllowed(url);

    public static bool IsAllowedSteamCdnUri(Uri uri)
        => SteamCdnUrl.IsAllowed(uri);

    public static string Normalize(string? value, string size)
        => SteamCdnUrl.NormalizeIconUrl(value, size);
}
