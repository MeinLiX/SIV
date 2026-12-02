using SIV.Domain.Enums;
using SIV.UI.Utilities;
using Xunit;

namespace SIV.Tests.UI;

public class SteamMarketUrlTests
{
    [Fact]
    public void Build_EscapesSpecialCharactersAndUnicode()
    {
        var url = SteamMarketUrl.Build(730, "★ StatTrak™ Karambit | Doppler (Factory New)");

        Assert.StartsWith("https://steamcommunity.com/market/listings/730/", url);
        Assert.DoesNotContain(" ", url);
        Assert.Contains(Uri.EscapeDataString("★ StatTrak™ Karambit | Doppler (Factory New)"), url);
    }

    [Fact]
    public void Build_SimpleMarketHashName_FormatsExpectedUrl()
    {
        var url = SteamMarketUrl.Build(730, "Kilowatt Case");

        Assert.Equal("https://steamcommunity.com/market/listings/730/Kilowatt%20Case", url);
    }

    [Fact]
    public void GetTooltip_MatchesOpenLinkInSetting()
    {
        Assert.Equal("Open in Steam (Ctrl+Click → Browser)", SteamMarketUrl.GetTooltip(OpenLinkIn.SteamApp));
        Assert.Equal("Open in Browser (Ctrl+Click → Steam)", SteamMarketUrl.GetTooltip(OpenLinkIn.Browser));
    }

    [Theory]
    [InlineData(0u, "Kilowatt Case", false)]
    [InlineData(730u, "", false)]
    [InlineData(730u, "   ", false)]
    [InlineData(730u, "AK-47\r\nInject", false)]
    [InlineData(730u, "AK-47\0Null", false)]
    [InlineData(730u, "Kilowatt Case", true)]
    public void TryBuild_RejectsInvalidAppIdEmptyOrControlCharacters(uint appId, string name, bool expected)
    {
        var ok = SteamMarketUrl.TryBuild(appId, name, out var url);
        Assert.Equal(expected, ok);
        if (expected)
            Assert.True(SteamMarketUrl.IsAllowedMarketUri(url));
    }

    [Theory]
    [InlineData("https://steamcommunity.com/market/listings/730/Kilowatt%20Case", true)]
    [InlineData("http://steamcommunity.com/market/listings/730/Kilowatt%20Case", false)]
    [InlineData("https://evil.com/market/listings/730/Kilowatt%20Case", false)]
    [InlineData("https://steamcommunity.com/profiles/123", false)]
    [InlineData("https://user@steamcommunity.com/market/listings/730/Item", false)]
    public void IsAllowedMarketUri_EnforcesStrictSteamCommunityListingsUrl(string url, bool expected)
    {
        Assert.Equal(expected, SteamMarketUrl.IsAllowedMarketUri(url));
    }

    [Theory]
    [InlineData("steam://openurl/https://steamcommunity.com/market/listings/730/Kilowatt%20Case", true)]
    [InlineData("steam://openurl/https://evil.com/phish", false)]
    [InlineData("steam://rungameid/730", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    public void IsAllowedSteamOpenUrl_EnforcesStrictSteamOpenUrlScheme(string uri, bool expected)
    {
        Assert.Equal(expected, SteamMarketUrl.IsAllowedSteamOpenUrl(uri));
    }
}
