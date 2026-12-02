using SIV.UI.Utilities;
using Xunit;

namespace SIV.Tests.UI;

public class SteamIconUrlTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("econ/default_generated/weapon_ak47")]
    [InlineData("ECON/tools/casket")]
    public void Normalize_NullEmptyOrRelativeEconPath_ReturnsEmpty(string? input)
    {
        Assert.Equal(string.Empty, SteamIconUrl.Normalize(input, "256x256"));
    }

    [Fact]
    public void Normalize_IconHash_PrependsEconomyBaseAndAppendsSize()
    {
        var result = SteamIconUrl.Normalize("  -9a81dlWLwJ2UUGcVs_nsVtzdOEdtWwKGZZLQHTxDZ7I56KU0Zwwo4NUX4oFJZEHLbXH5ApeO4YmlhxYQknCRvCo04DEVlxk  ", "256x256");

        Assert.Equal(
            "https://community.fastly.steamstatic.com/economy/image/-9a81dlWLwJ2UUGcVs_nsVtzdOEdtWwKGZZLQHTxDZ7I56KU0Zwwo4NUX4oFJZEHLbXH5ApeO4YmlhxYQknCRvCo04DEVlxk/256x256",
            result);
    }

    [Fact]
    public void Normalize_AbsoluteSteamEconomyUrlWithoutSize_AppendsSize()
    {
        var result = SteamIconUrl.Normalize("https://community.fastly.steamstatic.com/economy/image/abc123/", "330x330");

        Assert.Equal("https://community.fastly.steamstatic.com/economy/image/abc123/330x330", result);
    }

    [Theory]
    [InlineData("https://community.fastly.steamstatic.com/economy/image/abc123/256x256")]
    [InlineData("https://community.fastly.steamstatic.com/economy/image/abc123/330x330/")]
    [InlineData("https://community.fastly.steamstatic.com/economy/image/abc123/360fx360f")]
    [InlineData("https://community.fastly.steamstatic.com/economy/image/abc123/360fx360f/")]
    public void Normalize_AbsoluteSteamEconomyUrlWithExistingSize_DoesNotDuplicateSize(string input)
    {
        var result = SteamIconUrl.Normalize(input, "256x256");

        Assert.Equal(input.TrimEnd('/'), result);
    }

    [Theory]
    [InlineData("https://example.com/images/icon.png")]
    [InlineData("http://community.fastly.steamstatic.com/economy/image/abc123/256x256")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("https://steamstatic.com.evil.com/economy/image/abc123")]
    [InlineData("https://user@community.fastly.steamstatic.com/economy/image/abc123")]
    [InlineData("https://community.fastly.steamstatic.com:8443/economy/image/abc123")]
    [InlineData("../../etc/passwd")]
    [InlineData("abc?inject=1")]
    [InlineData("abc\r\nHeader: bad")]
    public void Normalize_UntrustedNonHttpsOrInjectionUrls_ReturnsEmpty(string input)
    {
        Assert.Equal(string.Empty, SteamIconUrl.Normalize(input, "256x256"));
    }

    [Theory]
    [InlineData("https://avatars.steamstatic.com/abc_full.jpg", true)]
    [InlineData("https://community.fastly.steamstatic.com/economy/image/abc", true)]
    [InlineData("https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/730/icon.jpg", true)]
    [InlineData("http://avatars.steamstatic.com/abc_full.jpg", false)]
    [InlineData("https://evil.com/abc.jpg", false)]
    [InlineData("https://.steamstatic.com/abc.jpg", false)]
    public void IsAllowedSteamCdnUrl_EnforcesHttpsSteamCdnAllowlist(string url, bool expected)
    {
        Assert.Equal(expected, SteamIconUrl.IsAllowedSteamCdnUrl(url));
    }
}
