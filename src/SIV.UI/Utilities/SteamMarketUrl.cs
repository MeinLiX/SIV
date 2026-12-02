using SIV.Domain.Enums;
using System.Diagnostics;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace SIV.UI.Utilities;

public static class SteamMarketUrl
{
    private const string MarketListingsBase = "https://steamcommunity.com/market/listings";
    private const string SteamOpenUrlPrefix = "steam://openurl/";
    private const int MaxMarketHashNameLength = 512;
    private const int VK_CONTROL = 0x11;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public static string Build(uint appId, string marketHashName)
    {
        return $"{MarketListingsBase}/{appId}/{Uri.EscapeDataString(marketHashName)}";
    }

    public static bool TryBuild(uint appId, string? marketHashName, out string url)
    {
        url = string.Empty;
        if (appId == 0 || string.IsNullOrWhiteSpace(marketHashName))
            return false;

        var trimmed = marketHashName.Trim();
        if (trimmed.Length > MaxMarketHashNameLength)
            return false;

        foreach (var c in trimmed)
        {
            if (char.IsControl(c))
                return false;
        }

        var candidate = Build(appId, trimmed);
        if (!IsAllowedMarketUri(candidate))
            return false;

        url = candidate;
        return true;
    }

    public static bool IsAllowedMarketUri(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "steamcommunity.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            && uri.AbsolutePath.StartsWith("/market/listings/", StringComparison.Ordinal);
    }

    public static bool IsAllowedSteamOpenUrl(string? steamUri)
    {
        if (string.IsNullOrWhiteSpace(steamUri)
            || !steamUri.StartsWith(SteamOpenUrlPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var innerUrl = steamUri[SteamOpenUrlPrefix.Length..];
        if (!IsAllowedMarketUri(innerUrl))
            return false;

        return Uri.TryCreate(steamUri, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, "steam", StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "openurl", StringComparison.OrdinalIgnoreCase);
    }

    public static void Open(uint appId, string marketHashName, OpenLinkIn setting)
    {
        if (!TryBuild(appId, marketHashName, out var url))
            return;

        var ctrlPressed = IsCtrlPressed();
        var useSteam = setting == OpenLinkIn.SteamApp;

        if (ctrlPressed)
            useSteam = !useSteam;

        if (useSteam)
        {
            var steamUrl = $"{SteamOpenUrlPrefix}{url}";
            if (IsAllowedSteamOpenUrl(steamUrl))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(steamUrl) { UseShellExecute = true });
                    return;
                }
                catch
                {
                    // Steam not installed or not registered — fall through to browser
                }
            }
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No default browser registered or shell launch failed — avoid crashing UI thread
        }
    }

    public static string GetTooltip(OpenLinkIn setting)
    {
        return setting == OpenLinkIn.SteamApp
            ? "Open in Steam (Ctrl+Click → Browser)"
            : "Open in Browser (Ctrl+Click → Steam)";
    }

    private static bool IsCtrlPressed()
    {
        return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
    }
}
