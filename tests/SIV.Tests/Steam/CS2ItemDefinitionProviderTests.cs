using Microsoft.Extensions.Logging.Abstractions;
using SIV.Domain.Enums;
using SIV.Infrastructure.Steam.GC;
using System.Reflection;
using Xunit;

namespace SIV.Tests.Steam;

public sealed class CS2ItemDefinitionProviderTests : IDisposable
{
    private readonly CS2ItemDefinitionProvider _provider = new(NullLogger<CS2ItemDefinitionProvider>.Instance);

    public void Dispose() => _provider.Dispose();

    [Fact]
    public void GetMarketHashName_SpecialItem_StorageUnit()
    {
        Assert.Equal("Storage Unit", _provider.GetMarketHashName(1201, 0, 0f, 0, 0, 0, quality: 4));
    }

    [Fact]
    public void GetMarketHashName_KnifeAndStatTrakKnife_OrderStarBeforeStatTrak()
    {
        var vanilla = _provider.GetMarketHashName(507, 0, 0f, 0, 0, 0, quality: 3);
        var statTrakVanilla = _provider.GetMarketHashName(507, 0, 0f, 0, 0, 0, quality: 9);

        Assert.Equal("★ Karambit", vanilla);
        Assert.Equal("★ StatTrak™ Karambit", statTrakVanilla);
    }

    [Fact]
    public void GetMarketHashName_WeaponSkin_AppliesStatTrakAndSouvenirPrefixes()
    {
        var normal = _provider.GetMarketHashName(7, 282, 0.20f, 0, 0, 0, quality: 4);
        var statTrak = _provider.GetMarketHashName(7, 282, 0.20f, 0, 0, 0, quality: 9);
        var souvenir = _provider.GetMarketHashName(9, 344, 0.05f, 0, 0, 0, quality: 12);

        Assert.NotNull(normal);
        Assert.StartsWith("AK-47 | ", normal);
        Assert.EndsWith("(Field-Tested)", normal);

        Assert.NotNull(statTrak);
        Assert.StartsWith("StatTrak™ AK-47 | ", statTrak);
        Assert.EndsWith("(Field-Tested)", statTrak);

        Assert.NotNull(souvenir);
        Assert.StartsWith("Souvenir AWP | ", souvenir);
        Assert.EndsWith("(Factory New)", souvenir);
    }

    [Theory]
    [InlineData(0.001f, "Factory New", ItemExterior.FactoryNew)]
    [InlineData(0.06999f, "Factory New", ItemExterior.FactoryNew)]
    [InlineData(0.07f, "Minimal Wear", ItemExterior.MinimalWear)]
    [InlineData(0.14999f, "Minimal Wear", ItemExterior.MinimalWear)]
    [InlineData(0.15f, "Field-Tested", ItemExterior.FieldTested)]
    [InlineData(0.37999f, "Field-Tested", ItemExterior.FieldTested)]
    [InlineData(0.38f, "Well-Worn", ItemExterior.WellWorn)]
    [InlineData(0.44999f, "Well-Worn", ItemExterior.WellWorn)]
    [InlineData(0.45f, "Battle-Scarred", ItemExterior.BattleScarred)]
    [InlineData(0.99f, "Battle-Scarred", ItemExterior.BattleScarred)]
    public void ExteriorBoundary_MatchesBetweenProviderAndGCService(
        float wear, string expectedText, ItemExterior expectedEnum)
    {
        var mhn = _provider.GetMarketHashName(7, 282, wear, 0, 0, 0, quality: 4);
        Assert.NotNull(mhn);
        Assert.EndsWith($"({expectedText})", mhn);

        var getExteriorMethod = typeof(CS2GCService).GetMethod("GetExterior", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(getExteriorMethod);
        var actualEnum = (ItemExterior)getExteriorMethod!.Invoke(null, [wear])!;
        Assert.Equal(expectedEnum, actualEnum);
    }

    [Fact]
    public void GetMarketHashName_StickersAndGraffiti_DoNotReceiveQualityPrefix()
    {
        var sticker = _provider.GetMarketHashName(1209, 0, 0f, stickerKitId: 1, keychainId: 0, graffitiTintId: 0, quality: 9);
        var graffiti = _provider.GetMarketHashName(1348, 0, 0f, stickerKitId: 1, keychainId: 0, graffitiTintId: 1, quality: 9);

        if (sticker is not null)
            Assert.DoesNotContain("StatTrak™", sticker);
        if (graffiti is not null)
            Assert.DoesNotContain("StatTrak™", graffiti);
    }

    [Theory]
    [InlineData(1201u, 0, 4, true, true)]     // Casket
    [InlineData(1201u, 0, 4, false, true)]    // Storage unit defIndex
    [InlineData(1349u, 0, 4, false, true)]    // Unsealed graffiti
    [InlineData(42u, 0, 0, false, true)]      // Default CT knife
    [InlineData(59u, 0, 0, false, true)]      // Default T knife
    [InlineData(49u, 0, 0, false, true)]      // C4 Explosive
    [InlineData(5028u, 0, 0, false, true)]    // Default stock glove
    [InlineData(7u, 0, 0, false, true)]       // Stock AK-47
    [InlineData(7u, 282, 4, false, false)]    // Painted AK-47 skin
    [InlineData(7u, 282, 9, false, false)]    // StatTrak AK-47 skin
    [InlineData(507u, 0, 3, false, false)]    // Vanilla Karambit
    [InlineData(1348u, 0, 4, false, false)]   // Sealed Graffiti
    [InlineData(1209u, 0, 4, false, false)]   // Sticker
    [InlineData(4001u, 0, 4, false, false)]   // Case
    public void IsKnownNonMarketable_ClassifiesItemsAccurately(
        uint defIndex, int paintIndex, int quality, bool isCasket, bool expectedNonMarketable)
    {
        var actual = _provider.IsKnownNonMarketable(defIndex, paintIndex, quality, isCasket);
        Assert.Equal(expectedNonMarketable, actual);
    }

    [Fact]
    public void BuildGroupKey_DistinguishesQualityAndGraffitiTint()
    {
        var buildGroupKey = typeof(CS2GCService).GetMethod("BuildGroupKey", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(buildGroupKey);

        var normalAk = (string)buildGroupKey!.Invoke(null, [7u, 282, 0.20f, false, 0, 0, 4, 0])!;
        var statTrakAk = (string)buildGroupKey.Invoke(null, [7u, 282, 0.20f, false, 0, 0, 9, 0])!;
        var souvenirAk = (string)buildGroupKey.Invoke(null, [7u, 282, 0.20f, false, 0, 0, 12, 0])!;

        Assert.NotEqual(normalAk, statTrakAk);
        Assert.NotEqual(normalAk, souvenirAk);
        Assert.NotEqual(statTrakAk, souvenirAk);

        var graffitiTint1 = (string)buildGroupKey.Invoke(null, [1348u, 0, 0f, false, 100, 0, 4, 1])!;
        var graffitiTint2 = (string)buildGroupKey.Invoke(null, [1348u, 0, 0f, false, 100, 0, 4, 2])!;
        Assert.NotEqual(graffitiTint1, graffitiTint2);
    }
}
