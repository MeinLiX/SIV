using Microsoft.Extensions.Logging.Abstractions;
using SIV.Infrastructure.Steam.GC;
using System.Reflection;
using Xunit;

namespace SIV.Tests.Steam;

public class CS2ItemsGameSchemaTests : IDisposable
{
    private readonly string _tempDir;

    public CS2ItemsGameSchemaTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-schema-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void ParseSinglePass_ExtractsAllSectionsPrefabsAndLocalizationDeterministically()
    {
        var itemsGamePath = Path.Combine(_tempDir, "items_game.txt");
        var locPath = Path.Combine(_tempDir, "csgo_english.txt");

        File.WriteAllText(itemsGamePath, """
            "items_game"
            {
                "qualities"
                {
                    "strange"
                    {
                        "value"     "9"
                        "hexColor"  "#CF6A32"
                    }
                    "tournament"
                    {
                        "value"     "12"
                        "hexColor"  "#FFD700"
                    }
                }
                "colors"
                {
                    "desc_ancient"
                    {
                        "hex_color" "#eb4b4b"
                    }
                }
                "graffiti_tints"
                {
                    "blood_red"
                    {
                        "id"        "5"
                    }
                }
                "prefabs"
                {
                    "custom_untradable_base"
                    {
                        "attributes"
                        {
                            "cannot trade"  "1"
                        }
                    }
                    "custom_medal_prefab"
                    {
                        "prefab"    "custom_untradable_base"
                    }
                }
                "items"
                {
                    "1355"
                    {
                        "name"      "keychain"
                        "item_name" "#CSGO_Tool_Keychain"
                    }
                    "4001"
                    {
                        "name"              "crate_test_case"
                        "prefab"            "weapon_case"
                        "item_name"         "#CSGO_Test_Case"
                        "image_inventory"   "econ/weapon_cases/test_case"
                        "attributes"
                        {
                            "set supply crate series"
                            {
                                "value"     "77"
                            }
                        }
                    }
                    "9001"
                    {
                        "name"      "service_medal_test"
                        "prefab"    "custom_medal_prefab"
                        "item_name" "#CSGO_Service_Medal"
                    }
                    "9002"
                    {
                        "name"      "direct_untradable"
                        "item_name" "#CSGO_Direct_Untradable"
                        "attributes"
                        {
                            "cannot trade"  "1"
                        }
                    }
                }
                "paint_kits"
                {
                    "282"
                    {
                        "name"              "cu_ak47_cobra"
                        "description_tag"   "#PaintKit_cu_ak47_cobra_Tag"
                    }
                }
                "sticker_kits"
                {
                    "50"
                    {
                        "name"              "test_sticker"
                        "item_name"         "#StickerKit_test"
                        "sticker_material"  "stickers/test"
                    }
                }
                "keychain_definitions"
                {
                    "10"
                    {
                        "name"              "kc_lil_ava"
                        "loc_name"          "#Keychain_kc_lil_ava"
                        "image_inventory"   "econ/keychains/kc_lil_ava"
                    }
                }
                "revolving_loot_lists"
                {
                    "77"    "set_test_loot"
                }
                "client_loot_lists"
                {
                    "set_test_loot"
                    {
                        "[cu_ak47_cobra]weapon_ak47"    "1" // inline comment
                    }
                }
                "item_sets"
                {
                    "set_test_collection"
                    {
                        "name"      "#CSGO_set_test"
                        "items"
                        {
                            "[cu_ak47_cobra]weapon_ak47"    "1"
                        }
                    }
                }
            }
            """);

        File.WriteAllText(locPath, """
            "lang"
            {
                "Language" "English"
                "Tokens"
                {
                    "CSGO_Tool_Keychain"        "Charm"
                    "CSGO_Test_Case"            "Test Case"
                    "CSGO_Service_Medal"        "2026 Service Medal"
                    "CSGO_Direct_Untradable"    "Locked Item"
                    "PaintKit_cu_ak47_cobra_Tag" "Redline"
                    "StickerKit_test"           "Cool Sticker"
                    "Keychain_kc_lil_ava"       "Lil' Ava"
                    "CSGO_set_test"             "The Test Collection"
                    "Attrib_SprayTintValue_5"   "Blood Red"
                }
            }
            """);

        var schemaType = typeof(CS2ItemDefinitionProvider).Assembly.GetType("SIV.Infrastructure.Steam.GC.CS2ItemsGameSchema");
        Assert.NotNull(schemaType);

        var loadMethod = schemaType!.GetMethod(
            "Load",
            BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(string), typeof(string), typeof(bool)]);
        Assert.NotNull(loadMethod);

        var schema = loadMethod!.Invoke(null, [itemsGamePath, locPath, false]);
        Assert.NotNull(schema);

        var providerCtor = typeof(CS2ItemDefinitionProvider).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [schemaType]);
        Assert.NotNull(providerCtor);

        var provider = (CS2ItemDefinitionProvider)providerCtor!.Invoke([schema]);

        // Verify localized names & market hash names
        Assert.Equal("Redline", provider.GetPaintKitName(282));
        Assert.Equal("Cool Sticker", provider.GetStickerKitName(50));
        Assert.Equal("Lil' Ava", provider.GetKeychainName(10));
        Assert.Equal("Test Case", provider.GetItemName(4001));
        Assert.Equal("#CF6A32", provider.GetQualityColor(9));
        Assert.Equal("#FFD700", provider.GetQualityColor(12));
        Assert.Equal("#eb4b4b", provider.GetRarityColor(6));

        // Verify inherited prefab and direct cannot-trade items are marked non-marketable
        Assert.True(provider.IsKnownNonMarketable(9001, 0, 4, false));
        Assert.True(provider.IsKnownNonMarketable(9002, 0, 4, false));
        Assert.False(provider.IsKnownNonMarketable(4001, 0, 4, false));

        // Verify weapon with attached charm resolves as weapon skin, NOT charm
        var akWithCharm = provider.GetMarketHashName(7, 282, 0.20f, stickerKitId: 0, keychainId: 10, graffitiTintId: 0, quality: 9);
        Assert.Equal("StatTrak™ AK-47 | Redline (Field-Tested)", akWithCharm);

        // Verify actual charm item (defIndex 1355) resolves as charm
        var charmMhn = provider.GetMarketHashName(1355, 0, 0f, stickerKitId: 0, keychainId: 10, graffitiTintId: 0, quality: 4);
        Assert.Equal("Charm | Lil' Ava", charmMhn);

        // Verify paint kits for weapon are resolved and cached
        var akPaints1 = provider.GetPaintKitsForWeapon(7);
        var akPaints2 = provider.GetPaintKitsForWeapon(7);
        Assert.Single(akPaints1);
        Assert.Equal("Redline", akPaints1[0].Name);
        Assert.Same(akPaints1, akPaints2);
    }

    [Fact]
    public async Task PopulateIconCache_IsThreadSafeUnderConcurrentUpdates()
    {
        var provider = new CS2ItemDefinitionProvider(NullLogger<CS2ItemDefinitionProvider>.Instance);

        var tasks = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                provider.PopulateIconCache(new Dictionary<string, string>
                {
                    [$"Item-{t}-{i}"] = $"hash-{t}-{i}",
                    ["AK-47"] = $"hash-{t}"
                });
                _ = provider.GetItemIconPath(7, 0);
            }
        }));

        await Task.WhenAll(tasks);
        Assert.NotNull(provider.GetItemIconPath(7, 0));
    }
}
