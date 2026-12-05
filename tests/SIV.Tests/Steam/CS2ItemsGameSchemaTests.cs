using Microsoft.Extensions.Logging.Abstractions;
using SIV.Infrastructure.Protos;
using SIV.Infrastructure.Steam;
using SIV.Infrastructure.Steam.GC;
using System.IO.Compression;
using System.Reflection;
using Xunit;

namespace SIV.Tests.Steam;

public sealed class CS2ItemsGameSchemaTests : IDisposable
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
            [typeof(string), typeof(string), typeof(bool), typeof(Action<string>)]);
        Assert.NotNull(loadMethod);

        var schema = loadMethod!.Invoke(null, [itemsGamePath, locPath, false, null]);
        Assert.NotNull(schema);

        // Also verify transparent .gz decompression yields identical results
        var gzPath = itemsGamePath + ".gz";
        using (var src = File.OpenRead(itemsGamePath))
        using (var dst = File.Create(gzPath))
        using (var gz = new GZipStream(dst, CompressionLevel.SmallestSize))
            src.CopyTo(gz);

        var gzSchema = loadMethod.Invoke(null, [gzPath, locPath, false, null]);
        Assert.NotNull(gzSchema);

        var providerCtor = typeof(CS2ItemDefinitionProvider).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [schemaType]);
        Assert.NotNull(providerCtor);

        var provider = (CS2ItemDefinitionProvider)providerCtor!.Invoke([schema]);
        var gzProvider = (CS2ItemDefinitionProvider)providerCtor.Invoke([gzSchema]);

        // Verify localized names & market hash names (both plain and .gz)
        Assert.Equal("Redline", provider.GetPaintKitName(282));
        Assert.Equal("Redline", gzProvider.GetPaintKitName(282));
        Assert.Equal("Cool Sticker", provider.GetStickerKitName(50));
        Assert.Equal("Cool Sticker", gzProvider.GetStickerKitName(50));
        Assert.Equal("Lil' Ava", provider.GetKeychainName(10));
        Assert.Equal("Test Case", provider.GetItemName(4001));
        Assert.Equal("#CF6A32", provider.GetQualityColor(9));
        Assert.Equal("#FFD700", provider.GetQualityColor(12));
        Assert.Equal("#FFD7AA", provider.GetQualityColor(13));
        Assert.Equal("#B43232", provider.GetQualityColor(14));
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

    [Fact]
    public void MapToInventoryItem_Parses5thStickerSlotTradeProtection312AndDisplayCaseCharm322()
    {
        using var conn = new SteamConnectionService();
        using var webSession = new SteamWebSession(conn, NullLogger<SteamWebSession>.Instance);
        using var gc = new CS2GCService(conn, webSession, NullLogger<CS2GCService>.Instance);

        var future75 = (uint)DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds();
        var future312 = (uint)DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();

        static CSOEconItemAttribute IntAttr(uint def, int value) =>
            new() { DefIndex = def, ValueBytes = BitConverter.GetBytes((uint)value) };
        static CSOEconItemAttribute FloatAttr(uint def, float value) =>
            new() { DefIndex = def, ValueBytes = BitConverter.GetBytes(value) };

        var proto = new CSOEconItem
        {
            Id = 55555,
            DefIndex = 7, // AK-47
            Quality = 4,
            Rarity = 5,
            Attribute =
            [
                FloatAttr(6, 282f),          // PaintIndex
                FloatAttr(8, 0.12f),         // PaintWear
                IntAttr(113, 101),           // Slot 0 sticker id
                IntAttr(129, 505),           // Slot 4 (5th) sticker id
                FloatAttr(130, 0.25f),       // Slot 4 wear
                FloatAttr(131, 1.1f),        // Slot 4 scale
                FloatAttr(132, 45f),         // Slot 4 rotation
                FloatAttr(286, 0.1f),        // Slot 4 offset x
                FloatAttr(287, -0.2f),       // Slot 4 offset y
                IntAttr(294, 1),             // Slot 4 schema
                IntAttr(322, 42),            // Display case charm id fallback
                IntAttr(75, (int)future75),  // Normal trade lock (3 days)
                IntAttr(312, (int)future312) // July 2025 Trade Protection (7 days)
            ]
        };

        var mapMethod = typeof(CS2GCService).GetMethod("MapToInventoryItem", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(mapMethod);

        var mapped = (SIV.Domain.Entities.InventoryItem)mapMethod!.Invoke(gc, [proto])!;

        Assert.Equal(2, mapped.Stickers.Count);
        var fifth = mapped.Stickers.First(s => s.Slot == 4);
        Assert.Equal(505, fifth.StickerId);
        Assert.Equal(0.25f, fifth.Wear, 3);
        Assert.Equal(1.1f, fifth.Scale, 3);
        Assert.Equal(45f, fifth.Rotation, 3);
        Assert.Equal(0.1f, fifth.OffsetX, 3);
        Assert.Equal(-0.2f, fifth.OffsetY, 3);

        Assert.NotNull(mapped.Keychain);
        Assert.Equal(42, mapped.Keychain!.KeychainId);

        Assert.True(mapped.IsTemporaryTradeLock);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(future312), mapped.TradeLockExpiresAt);
    }

    [Fact]
    public void IsValidLocalizationFile_AcceptsUtf8BomWithLeadingBlankLineAndRejectsHtml()
    {
        var validPath = Path.Combine(_tempDir, "bom_blank_loc.txt");
        File.WriteAllBytes(validPath, [0xEF, 0xBB, 0xBF, (byte)'\n', .. System.Text.Encoding.UTF8.GetBytes("\"lang\"\n{\n\"Tokens\"\n{\n\"CSGO_Tool_Casket_Tag\" \"Storage Unit\"\n}\n}\n")]);

        var htmlPath = Path.Combine(_tempDir, "html_loc.txt");
        File.WriteAllText(htmlPath, "\n  <html>404 Not Found</html>");

        var schemaType = typeof(CS2ItemDefinitionProvider).Assembly.GetType("SIV.Infrastructure.Steam.GC.CS2ItemsGameSchema");
        var method = schemaType!.GetMethod("IsValidLocalizationFile", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        Assert.True((bool)method!.Invoke(null, [validPath])!);
        Assert.False((bool)method.Invoke(null, [htmlPath])!);
    }

    [Fact]
    public void ShareIconsByDefIndex_DoesNotOverwriteDifferentStickersOrSkinsSharingDefIndex()
    {
        var method = typeof(CS2GCService).GetMethod("ShareIconsByDefIndex", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var items = new List<SIV.Domain.Entities.InventoryItem>
        {
            new() { Id = 1, DefIndex = 1209, MarketHashName = "Sticker | s1mple (Holo) | Paris 2023", IconUrl = "icon-s1mple" },
            new() { Id = 2, DefIndex = 1209, MarketHashName = "Sticker | s1mple (Holo) | Paris 2023", IconUrl = "" },
            new() { Id = 3, DefIndex = 1209, MarketHashName = "Sticker | MOUZ (Gold) | Paris 2023", IconUrl = "" },
            new() { Id = 4, DefIndex = 7, PaintIndex = 282, MarketHashName = "AK-47 | Redline (Field-Tested)", IconUrl = "icon-ak-redline" },
            new() { Id = 5, DefIndex = 7, PaintIndex = 282, MarketHashName = "AK-47 | Redline (Minimal Wear)", IconUrl = "" },
            new() { Id = 6, DefIndex = 7, PaintIndex = 302, MarketHashName = "AK-47 | Vulcan (Field-Tested)", IconUrl = "" },
            new() { Id = 7, DefIndex = 4818, MarketHashName = "Dreams & Nightmares Case", IconUrl = "icon-case" },
            new() { Id = 8, DefIndex = 4818, MarketHashName = "Dreams & Nightmares Case", IconUrl = "" }
        };

        method!.Invoke(null, [items]);

        Assert.Equal("icon-s1mple", items[1].IconUrl);      // same sticker shares icon
        Assert.Equal("", items[2].IconUrl);                 // different sticker MUST NOT inherit s1mple icon
        Assert.Equal("icon-ak-redline", items[4].IconUrl);  // same skin shares icon across wear
        Assert.Equal("", items[5].IconUrl);                 // different AK skin MUST NOT inherit Redline icon
        Assert.Equal("icon-case", items[7].IconUrl);        // same case shares icon
    }

    [Fact]
    public async Task CS2IconIndex_ResolvesStickersSkinsCasesKeychainsAndRejectsUntrustedHosts()
    {
        var json = """
        {
            "econ/stickers/paris2023/sig_s1mple_holo": "https://community.akamai.steamstatic.com/economy/image/s1mple-hash",
            "econ/default_generated/weapon_ak47_cu_ak47_cobra_light": "https://community.akamai.steamstatic.com/economy/image/ak-redline-hash",
            "econ/weapon_cases/crate_community_30": "https://community.akamai.steamstatic.com/economy/image/dreams-case-hash",
            "econ/keychains/kc_lil_ava": "https://cdn.steamstatic.com/apps/730/icons/econ/keychains/kc_lil_ava.abc.png",
            "econ/stickers/evil": "https://evil.example.com/malicious.png"
        }
        """;

        var cachePath = Path.Combine(_tempDir, "cs2_images.json");
        await File.WriteAllTextAsync(cachePath, json);

        var iconIndexType = typeof(CS2ItemDefinitionProvider).Assembly.GetType("SIV.Infrastructure.Steam.GC.CS2IconIndex")!;
        var iconIndexCtor = iconIndexType.GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string), typeof(HttpClient), typeof(Func<DateTime>)])!;
        var iconIndex = iconIndexCtor.Invoke([_tempDir, null, null]);

        var ensureMethod = iconIndexType.GetMethod("EnsureLoadedAsync", BindingFlags.Instance | BindingFlags.Public)!;
        await (Task)ensureMethod.Invoke(iconIndex, [CancellationToken.None])!;

        var tryGetSticker = iconIndexType.GetMethod("TryGetStickerIconUrl", BindingFlags.Instance | BindingFlags.Public)!;
        object?[] stickerArgs = ["paris2023/sig_s1mple_holo", ""];
        Assert.True((bool)tryGetSticker.Invoke(iconIndex, stickerArgs)!);
        Assert.Equal("https://community.akamai.steamstatic.com/economy/image/s1mple-hash", (string)stickerArgs[1]!);

        object?[] evilArgs = ["evil", ""];
        Assert.False((bool)tryGetSticker.Invoke(iconIndex, evilArgs)!);

        var tryGetSkin = iconIndexType.GetMethod("TryGetWeaponSkinIconUrl", BindingFlags.Instance | BindingFlags.Public)!;
        object?[] skinArgs = ["weapon_ak47", "cu_ak47_cobra", ""];
        Assert.True((bool)tryGetSkin.Invoke(iconIndex, skinArgs)!);
        Assert.Equal("https://community.akamai.steamstatic.com/economy/image/ak-redline-hash", (string)skinArgs[2]!);

        var tryGetIcon = iconIndexType.GetMethod("TryGetIconUrl", BindingFlags.Instance | BindingFlags.Public)!;
        object?[] caseArgs = ["econ/weapon_cases/crate_community_30", ""];
        Assert.True((bool)tryGetIcon.Invoke(iconIndex, caseArgs)!);
        Assert.Equal("https://community.akamai.steamstatic.com/economy/image/dreams-case-hash", (string)caseArgs[1]!);
    }
}
