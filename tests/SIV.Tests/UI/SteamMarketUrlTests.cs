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
}
