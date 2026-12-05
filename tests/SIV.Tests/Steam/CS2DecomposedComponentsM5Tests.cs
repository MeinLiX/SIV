using Microsoft.Extensions.Logging.Abstractions;
using ProtoBuf;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Infrastructure.Caching;
using SIV.Infrastructure.Protos;
using SIV.Infrastructure.Steam;
using SIV.Infrastructure.Steam.GC;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using Xunit;

namespace SIV.Tests.Steam;

public sealed class CS2DecomposedComponentsM5Tests : IDisposable
{
    private readonly string _tempDir;

    public CS2DecomposedComponentsM5Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-m5-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void ProtoReader_RoundTripsAllFieldsAttributesEquippedStateAndSkipsUnknownWireTypes()
    {
        var original = new CSOEconItem
        {
            Id = 9_876_543_210UL,
            AccountId = 123456789u,
            Inventory = 42u,
            DefIndex = 7,
            Quantity = 1u,
            Level = 2u,
            Quality = 9,
            Flags = 3u,
            Origin = 8u,
            CustomName = "Clutch AK",
            CustomDesc = "Ace round",
            InUse = true,
            Style = 1u,
            OriginalId = 9_876_543_000UL,
            Rarity = 6,
            Attribute =
            [
                new CSOEconItemAttribute { DefIndex = 6, ValueBytes = BitConverter.GetBytes(282f) },
                new CSOEconItemAttribute { DefIndex = 80, Value = 1337u }
            ],
            EquippedState =
            [
                new CSOEconItemEquipped { NewClass = 2u, NewSlot = 0u }
            ]
        };

        using var ms = new MemoryStream();
        Serializer.Serialize(ms, original);

        // Append unknown fields for wire types 0 (varint), 1 (64-bit), 2 (length-delimited), 5 (32-bit).
        // Field numbers >= 16 require multi-byte varint tags ((field << 3) >= 128).
        WriteVarint(ms, (25UL << 3) | 0);
        WriteVarint(ms, 128UL);
        WriteVarint(ms, (26UL << 3) | 1);
        ms.Write([1, 2, 3, 4, 5, 6, 7, 8]);
        WriteVarint(ms, (27UL << 3) | 2);
        WriteVarint(ms, 3UL);
        ms.Write([(byte)'a', (byte)'b', (byte)'c']);
        WriteVarint(ms, (28UL << 3) | 5);
        ms.Write([9, 10, 11, 12]);

        var parsed = CS2EconItemProtoReader.ParseEconItem(ms.ToArray());

        Assert.Equal(original.Id, parsed.Id);
        Assert.Equal(original.AccountId, parsed.AccountId);
        Assert.Equal(original.Inventory, parsed.Inventory);
        Assert.Equal(original.DefIndex, parsed.DefIndex);
        Assert.Equal(original.Quantity, parsed.Quantity);
        Assert.Equal(original.Level, parsed.Level);
        Assert.Equal(original.Quality, parsed.Quality);
        Assert.Equal(original.Flags, parsed.Flags);
        Assert.Equal(original.Origin, parsed.Origin);
        Assert.Equal(original.CustomName, parsed.CustomName);
        Assert.Equal(original.CustomDesc, parsed.CustomDesc);
        Assert.True(parsed.InUse);
        Assert.Equal(original.Style, parsed.Style);
        Assert.Equal(original.OriginalId, parsed.OriginalId);
        Assert.Equal(original.Rarity, parsed.Rarity);

        Assert.Equal(2, parsed.Attribute.Count);
        Assert.Equal(6u, parsed.Attribute[0].DefIndex);
        Assert.Equal(282f, BitConverter.ToSingle(parsed.Attribute[0].ValueBytes, 0));
        Assert.Equal(80u, parsed.Attribute[1].DefIndex);
        Assert.Equal(1337u, parsed.Attribute[1].Value);

        Assert.Single(parsed.EquippedState);
        Assert.Equal(2u, parsed.EquippedState[0].NewClass);
        Assert.Equal(0u, parsed.EquippedState[0].NewSlot);
    }

    [Fact]
    public void ProtoReader_ThrowsOnTruncatedVarintOrUnsupportedWireType()
    {
        // Truncated varint (MSB set with no following byte)
        Assert.Throws<InvalidOperationException>(() => CS2EconItemProtoReader.ParseEconItem([0x08, 0x80]));
        // Unsupported wire type 3 (start group)
        Assert.Throws<InvalidOperationException>(() => CS2EconItemProtoReader.ParseEconItem([(byte)((20 << 3) | 3)]));
    }

    [Fact]
    public void InventoryItemMapper_MapsAttributesWithoutConcreteProviderDowncast()
    {
        var stubDefs = new StubItemDefinitionProvider();
        var mapper = new CS2InventoryItemMapper(stubDefs, NullLogger.Instance);

        var futureLock = (uint)DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeSeconds();
        static CSOEconItemAttribute IntAttr(uint def, int value) =>
            new() { DefIndex = def, ValueBytes = BitConverter.GetBytes((uint)value) };
        static CSOEconItemAttribute FloatAttr(uint def, float value) =>
            new() { DefIndex = def, ValueBytes = BitConverter.GetBytes(value) };

        // StatTrak promotion via KillEater attr 80
        var statTrakProto = new CSOEconItem
        {
            Id = 100,
            OriginalId = 90,
            DefIndex = 7,
            Quality = 4,
            Rarity = 5,
            Attribute =
            [
                FloatAttr(6, 282f),
                FloatAttr(8, 0.12f),
                IntAttr(80, 42),
                IntAttr(75, (int)futureLock)
            ]
        };
        var statTrakItem = mapper.MapToInventoryItem(statTrakProto);
        Assert.Equal(9, statTrakItem.Quality);
        Assert.Equal(ItemExterior.MinimalWear, statTrakItem.Exterior);
        Assert.True(statTrakItem.CanFetchMarketPrice);
        Assert.True(statTrakItem.IsTemporaryTradeLock);

        // Souvenir (quality 12) stays 12 even with KillEater attr 80
        var souvenirProto = new CSOEconItem
        {
            Id = 101,
            DefIndex = 7,
            Quality = 12,
            Attribute = [FloatAttr(6, 282f), FloatAttr(8, 0.05f), IntAttr(80, 1)]
        };
        var souvenirItem = mapper.MapToInventoryItem(souvenirProto);
        Assert.Equal(12, souvenirItem.Quality);

        // Cannot-trade attr 2 suppresses CanFetchMarketPrice even if trade lock attr is present
        var lockedProto = new CSOEconItem
        {
            Id = 102,
            DefIndex = 7,
            Quality = 4,
            Attribute = [FloatAttr(6, 282f), IntAttr(2, 1), IntAttr(75, (int)futureLock)]
        };
        Assert.False(mapper.MapToInventoryItem(lockedProto).CanFetchMarketPrice);
        Assert.True(CS2InventoryItemMapper.HasCannotTradeAttribute(lockedProto));

        // Sealed Graffiti uses + tint
        var graffitiProto = new CSOEconItem
        {
            Id = 103,
            DefIndex = 1348,
            Quality = 4,
            Attribute = [IntAttr(113, 50), IntAttr(232, 50), IntAttr(233, 5)]
        };
        var graffiti = mapper.MapToInventoryItem(graffitiProto);
        Assert.True(graffiti.IsGraffiti);
        Assert.Equal(50, graffiti.GraffitiUsesRemaining);
        Assert.Equal(5, graffiti.GraffitiTintId);

        // Casket membership (64-bit low=272, high=273) and casket itself (attr 270)
        const ulong expectedCasketId = 0x0000_000A_0000_002BUL;
        var insideCasket = new CSOEconItem
        {
            Id = 104,
            DefIndex = 4001,
            Attribute =
            [
                IntAttr(272, unchecked((int)(uint)(expectedCasketId & 0xFFFF_FFFF))),
                IntAttr(273, unchecked((int)(uint)(expectedCasketId >> 32)))
            ]
        };
        Assert.True(CS2InventoryItemMapper.IsContainedInCasket(insideCasket));
        Assert.Equal(expectedCasketId, CS2InventoryItemMapper.GetCasketIdFromAttributes(insideCasket));

        var casketItem = mapper.MapToInventoryItem(new CSOEconItem
        {
            Id = expectedCasketId,
            DefIndex = 1201,
            Attribute = [IntAttr(270, 250)]
        });
        Assert.True(casketItem.IsCasket);
        Assert.Equal(250, casketItem.CasketItemCount);
        Assert.False(casketItem.CanFetchMarketPrice);

        // AcquiredOrder ranks highest Max(Id, OriginalId) first
        var ordered = new List<InventoryItem>
        {
            new() { Id = 10, OriginalId = 500 },
            new() { Id = 200, OriginalId = 200 },
            new() { Id = 50, OriginalId = 50 }
        };
        CS2InventoryItemMapper.ApplyAcquiredOrder(ordered);
        Assert.Equal(3, ordered[0].AcquiredOrder); // Max(10, 500) = 500 -> newest
        Assert.Equal(2, ordered[1].AcquiredOrder); // 200
        Assert.Equal(1, ordered[2].AcquiredOrder); // 50
    }

    [Fact]
    public async Task WebInventoryEnricher_PaginatesWithTopLevelCursorBooleanFlagsAndFiltersStickerUrls()
    {
        var stubDefs = new StubItemDefinitionProvider();
        var mapper = new CS2InventoryItemMapper(stubDefs, NullLogger.Instance);
        var requestedUrls = new List<string>();

        using var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);

            if (!url.Contains("start_assetid=", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                        "success": true,
                        "more_items": true,
                        "last_assetid": "cursor-page-1",
                        "assets": [
                            { "assetid": "1001", "classid": "c1", "instanceid": "0" }
                        ],
                        "descriptions": [
                            {
                                "classid": "c1",
                                "instanceid": "0",
                                "icon_url_large": "ak-icon-hash",
                                "tradable": true,
                                "marketable": "1",
                                "market_hash_name": "AK-47 | Redline (Field-Tested)",
                                "descriptions": [
                                    {
                                        "value": "<div id=\"sticker_info\"><img src=\"https://community.akamai.steamstatic.com/economy/image/good-sticker\" title=\"Sticker: Good | Paris 2023\"><img src=\"https://evil.example.com/bad.png\" title=\"Sticker: Evil | Hack\"></div>"
                                    }
                                ]
                            }
                        ]
                    }
                    """);
            }

            return JsonResponse("""
                {
                    "success": 1,
                    "more_items": false,
                    "assets": [
                        { "assetid": "1002", "classid": "c2", "instanceid": "0" }
                    ],
                    "descriptions": [
                        {
                            "classid": "c2",
                            "instanceid": "0",
                            "icon_url": "awp-icon-hash",
                            "tradable": 0,
                            "marketable": 0,
                            "market_hash_name": "AWP | Asiimov (Field-Tested)",
                            "owner_descriptions": [
                                { "value": "This item is Trade-Protected until next week." }
                            ]
                        }
                    ]
                }
                """);
        });

        using var http = new HttpClient(handler);
        var enricher = new CS2WebInventoryEnricher(http, stubDefs, mapper, rateLimiter: null, NullLogger.Instance);

        var items = new List<InventoryItem>
        {
            new() { Id = 1001, DefIndex = 7, PaintIndex = 282, MarketHashName = "AK-47 | Redline (Field-Tested)" },
            new() { Id = 1002, DefIndex = 9, PaintIndex = 279, MarketHashName = "AWP | Asiimov (Field-Tested)" }
        };

        await enricher.EnrichFromWebApiAsync(76561198000000001UL, items, CancellationToken.None);

        Assert.Equal(2, requestedUrls.Count);
        Assert.Contains("start_assetid=cursor-page-1", requestedUrls[1]);

        Assert.Equal("ak-icon-hash", items[0].IconUrl);
        Assert.True(items[0].Tradable);
        Assert.True(items[0].Marketable);
        Assert.True(items[0].CanFetchMarketPrice);

        Assert.Equal("awp-icon-hash", items[1].IconUrl);
        Assert.False(items[1].Tradable);
        Assert.False(items[1].Marketable);
        Assert.True(items[1].IsTemporaryTradeLock);
        Assert.True(items[1].CanFetchMarketPrice);

        Assert.Equal(
            "https://community.akamai.steamstatic.com/economy/image/good-sticker",
            stubDefs.ResolveIconHash("Sticker | Good | Paris 2023"));
        Assert.Null(stubDefs.ResolveIconHash("Sticker | Evil | Hack"));
    }

    [Fact]
    public async Task WebInventoryEnricher_BreaksOnRepeatedCursorToPreventInfiniteLoop()
    {
        var mapper = new CS2InventoryItemMapper(null, NullLogger.Instance);
        var requestCount = 0;

        using var handler = new StubHttpMessageHandler(_ =>
        {
            requestCount++;
            return JsonResponse("""
                {
                    "success": 1,
                    "more_items": 1,
                    "last_assetid": "stuck-cursor",
                    "assets": [
                        { "assetid": "2001", "classid": "c1", "instanceid": "0" }
                    ],
                    "descriptions": [
                        {
                            "classid": "c1",
                            "instanceid": "0",
                            "icon_url": "case-icon",
                            "tradable": 1,
                            "marketable": 1,
                            "market_hash_name": "Dreams & Nightmares Case"
                        }
                    ]
                }
                """);
        });

        using var http = new HttpClient(handler);
        var enricher = new CS2WebInventoryEnricher(http, null, mapper, null, NullLogger.Instance);
        var items = new List<InventoryItem> { new() { Id = 2001, DefIndex = 4818, MarketHashName = "Dreams & Nightmares Case" } };

        await enricher.EnrichFromWebApiAsync(76561198000000001UL, items, CancellationToken.None);

        Assert.Equal(2, requestCount);
        Assert.Equal("case-icon", items[0].IconUrl);
    }

    [Fact]
    public async Task WebInventoryEnricher_RetriesTransient503AndPreservesPage1OnPage2RateLimit429()
    {
        var mapper = new CS2InventoryItemMapper(null, NullLogger.Instance);

        // Part A: transient 503 on page 2 recovers cleanly on retry
        var retryCalls = 0;
        using (var retryHandler = new StubHttpMessageHandler(req =>
        {
            retryCalls++;
            if (!req.RequestUri!.ToString().Contains("start_assetid=", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                        "success": 1,
                        "more_items": 1,
                        "last_assetid": "p1",
                        "assets": [{ "assetid": "3001", "classid": "c1", "instanceid": "0" }],
                        "descriptions": [{ "classid": "c1", "instanceid": "0", "icon_url": "p1-icon", "tradable": 1, "marketable": 1, "market_hash_name": "Item One" }]
                    }
                    """);
            }

            if (retryCalls == 2)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            return JsonResponse("""
                {
                    "success": 1,
                    "more_items": 0,
                    "assets": [{ "assetid": "3002", "classid": "c2", "instanceid": "0" }],
                    "descriptions": [{ "classid": "c2", "instanceid": "0", "icon_url": "p2-icon", "tradable": 1, "marketable": 1, "market_hash_name": "Item Two" }]
                }
                """);
        }))
        using (var retryHttp = new HttpClient(retryHandler))
        {
            var enricher = new CS2WebInventoryEnricher(
                retryHttp, null, mapper, null, NullLogger.Instance,
                delayAsync: static (_, _) => Task.CompletedTask);
            var items = new List<InventoryItem>
            {
                new() { Id = 3001, DefIndex = 4818, MarketHashName = "Item One" },
                new() { Id = 3002, DefIndex = 4818, MarketHashName = "Item Two" }
            };

            await enricher.EnrichFromWebApiAsync(76561198000000001UL, items, CancellationToken.None);

            Assert.Equal(3, retryCalls);
            Assert.Equal("p1-icon", items[0].IconUrl);
            Assert.Equal("p2-icon", items[1].IconUrl);
        }

        // Part B: HTTP 429 on page 2 reports Retry-After to rate limiter, stops without spin-retrying, and retains page 1
        var rateLimitCalls = 0;
        var rateLimiter = new RecordingRateLimiter();
        using var rlHandler = new StubHttpMessageHandler(req =>
        {
            rateLimitCalls++;
            if (!req.RequestUri!.ToString().Contains("start_assetid=", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                        "success": 1,
                        "more_items": 1,
                        "last_assetid": "p1",
                        "assets": [{ "assetid": "4001", "classid": "c1", "instanceid": "0" }],
                        "descriptions": [{ "classid": "c1", "instanceid": "0", "icon_url": "retained-p1-icon", "tradable": 1, "marketable": 1, "market_hash_name": "Retained Case" }]
                    }
                    """);
            }

            var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            tooMany.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return tooMany;
        });

        using var rlHttp = new HttpClient(rlHandler);
        var rlEnricher = new CS2WebInventoryEnricher(
            rlHttp, null, mapper, rateLimiter, NullLogger.Instance,
            delayAsync: static (_, _) => Task.CompletedTask);

        var partialItems = new List<InventoryItem>
        {
            new() { Id = 4001, DefIndex = 4818, MarketHashName = "Retained Case" },
            new() { Id = 4002, DefIndex = 4818, MarketHashName = "Missing Page 2 Case" }
        };

        await rlEnricher.EnrichFromWebApiAsync(76561198000000001UL, partialItems, CancellationToken.None);

        Assert.Equal(2, rateLimitCalls);
        Assert.Equal(1, rateLimiter.ThrottleCount);
        Assert.Equal(TimeSpan.FromSeconds(120), rateLimiter.LastRetryAfter);
        Assert.Equal("retained-p1-icon", partialItems[0].IconUrl);
        Assert.True(partialItems[0].Marketable);

        // Cached snapshot from page 1 also enriches casket items lock-free
        var casketItems = new List<InventoryItem>
        {
            new() { Id = 9901, DefIndex = 4818, MarketHashName = "Retained Case" }
        };
        rlEnricher.EnrichItemsFromCachedWebApi(casketItems);
        Assert.Equal("retained-p1-icon", casketItems[0].IconUrl);
        Assert.True(casketItems[0].Marketable);
    }

    [Fact]
    public void SchemaParser_AnonymousBraceBlockDoesNotCorruptSubsequentSections()
    {
        var itemsGamePath = Path.Combine(_tempDir, "items_game_anonymous.txt");
        File.WriteAllText(itemsGamePath, """
            "items_game"
            {
                {
                    "orphan_nested"
                    {
                        "noise" "1"
                    }
                }
                "qualities"
                {
                    "strange"
                    {
                        "value"     "9"
                        "hexColor"  "#CF6A32"
                    }
                }
                "items"
                {
                    "4001"
                    {
                        "name"      "crate_after_orphan"
                        "item_name" "#CSGO_After_Orphan"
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
            }
            """);

        var (schemaType, schema) = LoadSchemaViaReflection(itemsGamePath, locPath: null);
        using var provider = CreateProviderViaReflection(schemaType, schema);

        Assert.Equal("#CF6A32", provider.GetQualityColor(9));
        Assert.NotNull(provider.GetItemName(4001));
        Assert.NotNull(provider.GetPaintKitName(282));
    }

    [Fact]
    public async Task SchemaAssetCache_RejectsBomPrefixedHtmlAndRevalidatesValidLocalizationViaEtag304()
    {
        var step = 0;
        string? observedIfNoneMatch = null;
        using var handler = new StubHttpMessageHandler(req =>
        {
            step++;
            if (req.Headers.TryGetValues("If-None-Match", out var vals))
                observedIfNoneMatch = vals.FirstOrDefault();

            if (step == 1)
            {
                // BOM + blank line + HTML error page MUST be rejected
                var htmlBytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'\n' }
                    .Concat(Encoding.UTF8.GetBytes("  <html><body>404 Not Found</body></html>"))
                    .ToArray();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(htmlBytes)
                };
            }

            if (step == 2)
            {
                var locBytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'\n' }
                    .Concat(Encoding.UTF8.GetBytes("\"lang\"\n{\n\"Tokens\"\n{\n\"CSGO_Test\" \"Hello\"\n}\n}\n"))
                    .ToArray();
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(locBytes)
                };
                ok.Headers.ETag = new EntityTagHeaderValue("\"loc-v1\"");
                return ok;
            }

            var notMod = new HttpResponseMessage(HttpStatusCode.NotModified);
            notMod.Headers.ETag = new EntityTagHeaderValue("\"loc-v1\"");
            return notMod;
        });

        using var http = new HttpClient(handler);
        using var fileCache = new ConditionalHttpFileCache();
        using var assetCache = new CS2SchemaAssetCache(_tempDir, http, fileCache, NullLogger.Instance);

        // Step 1: BOM-prefixed HTML rejected and nothing written to disk
        var updated1 = await assetCache.RefreshLocalizationAsync();
        Assert.False(updated1);
        Assert.Null(assetCache.ResolveCachedLocalizationPath(allowBackgroundRefresh: false, onLocalizationUpdated: null));

        // Step 2: BOM-prefixed valid localization persisted as .gz + .meta.json
        var updated2 = await assetCache.RefreshLocalizationAsync();
        Assert.True(updated2);
        var cachedPath = assetCache.ResolveCachedLocalizationPath(allowBackgroundRefresh: false, onLocalizationUpdated: null);
        Assert.NotNull(cachedPath);
        Assert.EndsWith("csgo_english.txt.gz", cachedPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(_tempDir, "csgo_english.txt.meta.json")));

        // Step 3: ETag 304 returns false (no redundant schema reload)
        var updated3 = await assetCache.RefreshLocalizationAsync();
        Assert.False(updated3);
        Assert.Equal("\"loc-v1\"", observedIfNoneMatch);
    }

    [Fact]
    public async Task SchemaAssetCache_CachesClientVersionInRamAndRevalidatesViaEtag()
    {
        var callCount = 0;
        string? observedIfNoneMatch = null;
        using var handler = new StubHttpMessageHandler(req =>
        {
            callCount++;
            if (req.Headers.TryGetValues("If-None-Match", out var vals))
                observedIfNoneMatch = vals.FirstOrDefault();

            if (callCount == 1)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("PatchVersion=1.40.0\nClientVersion=2000999\n", Encoding.UTF8, "text/plain")
                };
                ok.Headers.ETag = new EntityTagHeaderValue("\"inf-v1\"");
                return ok;
            }

            var notMod = new HttpResponseMessage(HttpStatusCode.NotModified);
            notMod.Headers.ETag = new EntityTagHeaderValue("\"inf-v1\"");
            return notMod;
        });

        using var http = new HttpClient(handler);
        using var fileCache = new ConditionalHttpFileCache();
        using var assetCache = new CS2SchemaAssetCache(_tempDir, http, fileCache, NullLogger.Instance);

        var fetched = await assetCache.RefreshSteamInfAsync();
        Assert.Equal(2000999u, fetched);
        Assert.True(File.Exists(Path.Combine(_tempDir, "steam.inf.gz")));

        // Revalidation via 304 sends ETag and returns RAM-cached version
        var revalidated = await assetCache.RefreshSteamInfAsync();
        Assert.Equal(2000999u, revalidated);
        Assert.Equal("\"inf-v1\"", observedIfNoneMatch);

        // Deleting disk file proves GetCachedClientVersion serves from RAM within TTL (zero disk I/O)
        File.Delete(Path.Combine(_tempDir, "steam.inf.gz"));
        Assert.Equal(2000999u, assetCache.GetCachedClientVersion(fallbackVersion: 1u, allowBackgroundRefresh: false));
    }

    [Fact]
    public async Task ItemDefinitionProvider_GetContainerDropsHealsIconsAfterLateIndexLoadAndReturnsFreshInstances()
    {
        var itemsGamePath = WriteSampleSchemaFile("items_game_drops.txt");
        var locPath = WriteSampleLocFile("loc_drops.txt", "Redline", "Test Case");
        var (schemaType, schema) = LoadSchemaViaReflection(itemsGamePath, locPath);

        var iconCacheDir = Path.Combine(_tempDir, "icons");
        Directory.CreateDirectory(iconCacheDir);
        await File.WriteAllTextAsync(
            Path.Combine(iconCacheDir, "cs2_images.json"),
            """
            {
                "econ/default_generated/weapon_ak47_cu_ak47_cobra_light": "https://community.akamai.steamstatic.com/economy/image/ak-redline-cdn"
            }
            """);

        var iconIndexCtor = typeof(CS2IconIndex).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string), typeof(HttpClient), typeof(Func<DateTime>)])!;
        using var iconIndex = (CS2IconIndex)iconIndexCtor.Invoke([iconCacheDir, null, null]);

        var providerCtor = typeof(CS2ItemDefinitionProvider).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [schemaType, typeof(CS2IconIndex), typeof(string)])!;
        using var provider = (CS2ItemDefinitionProvider)providerCtor.Invoke([schema, iconIndex, itemsGamePath]);

        // Before iconIndex loads: drop icon is empty
        var dropsBefore = provider.GetContainerDrops(4001);
        Assert.Single(dropsBefore);
        Assert.Equal("AK-47 | Redline", dropsBefore[0].Name);
        Assert.Equal(string.Empty, dropsBefore[0].IconUrl);

        // After iconIndex loads: subsequent GetContainerDrops immediately heals IconUrl
        await provider.EnsureIconsLoadedAsync();
        var dropsAfter1 = provider.GetContainerDrops(4001);
        Assert.Single(dropsAfter1);
        Assert.Equal("https://community.akamai.steamstatic.com/economy/image/ak-redline-cdn", dropsAfter1[0].IconUrl);

        // Mutating caller's returned ContainerDropInfo must not affect subsequent callers
        dropsAfter1[0].IconUrl = "caller-mutation";
        var dropsAfter2 = provider.GetContainerDrops(4001);
        Assert.NotSame(dropsAfter1[0], dropsAfter2[0]);
        Assert.Equal("https://community.akamai.steamstatic.com/economy/image/ak-redline-cdn", dropsAfter2[0].IconUrl);
    }

    [Fact]
    public void ItemDefinitionProvider_ReloadWithLocalizationAtomicallySwapsSchemaAndDerivedIndexes()
    {
        var itemsGamePath = WriteSampleSchemaFile("items_game_reload.txt");
        var locV1Path = WriteSampleLocFile("loc_v1.txt", "Redline V1", "Case V1");
        var locV2Path = WriteSampleLocFile("loc_v2.txt", "Redline V2", "Case V2");

        var (schemaType, schema) = LoadSchemaViaReflection(itemsGamePath, locV1Path);
        var providerCtor = typeof(CS2ItemDefinitionProvider).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [schemaType, typeof(CS2IconIndex), typeof(string)])!;
        using var provider = (CS2ItemDefinitionProvider)providerCtor.Invoke([schema, null, itemsGamePath]);

        Assert.Equal("Redline V1", provider.GetPaintKitName(282));
        Assert.Equal("Case V1", provider.GetItemOrigins(282, 7)[0].Name);
        Assert.Equal("Redline V1", provider.GetPaintKitsForWeapon(7)[0].Name);

        var reloadMethod = typeof(CS2ItemDefinitionProvider).GetMethod(
            "ReloadWithLocalization",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        reloadMethod.Invoke(provider, [locV2Path, null]);

        Assert.Equal("Redline V2", provider.GetPaintKitName(282));
        Assert.Equal("Case V2", provider.GetItemOrigins(282, 7)[0].Name);
        Assert.Equal("Redline V2", provider.GetPaintKitsForWeapon(7)[0].Name);
    }

    [Fact]
    public async Task CS2GCService_EmptyLoadedCasketHitsCacheAndDisposeIsIdempotent()
    {
        using var conn = new SteamConnectionService();
        using var webSession = new SteamWebSession(conn, NullLogger<SteamWebSession>.Instance);
        using var gc = new CS2GCService(conn, webSession, NullLogger<CS2GCService>.Instance);

        // Simulate casket 999001 having already been fetched from GC with 0 items
        var loadedField = typeof(CS2GCService).GetField("_loadedCasketIds", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var loadedSet = (HashSet<ulong>)loadedField.GetValue(gc)!;
        loadedSet.Add(999001UL);

        var items = await gc.RequestCasketContentsAsync(999001UL, forceRefresh: false);
        Assert.Empty(items);

        // Dispose is idempotent and rejects subsequent calls cleanly
        gc.Dispose();
        gc.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => gc.RequestInventoryAsync());
    }

    private string WriteSampleSchemaFile(string fileName)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, """
            "items_game"
            {
                "items"
                {
                    "4001"
                    {
                        "name"      "crate_test_case"
                        "prefab"    "weapon_case"
                        "item_name" "#CSGO_Test_Case"
                        "attributes"
                        {
                            "set supply crate series"
                            {
                                "value" "77"
                            }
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
                "revolving_loot_lists"
                {
                    "77"    "set_test_loot"
                }
                "client_loot_lists"
                {
                    "set_test_loot"
                    {
                        "[cu_ak47_cobra]weapon_ak47" "1"
                    }
                }
            }
            """);
        return path;
    }

    private string WriteSampleLocFile(string fileName, string paintName, string caseName)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, $$"""
            "lang"
            {
                "Language" "English"
                "Tokens"
                {
                    "CSGO_Test_Case"                "{{caseName}}"
                    "PaintKit_cu_ak47_cobra_Tag"    "{{paintName}}"
                }
            }
            """);
        return path;
    }

    private static (Type SchemaType, object Schema) LoadSchemaViaReflection(string itemsGamePath, string? locPath)
    {
        var schemaType = typeof(CS2ItemDefinitionProvider).Assembly.GetType("SIV.Infrastructure.Steam.GC.CS2ItemsGameSchema")!;
        var loadMethod = schemaType.GetMethod(
            "Load",
            BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(string), typeof(string), typeof(bool), typeof(Action<string>)])!;
        var schema = loadMethod.Invoke(null, [itemsGamePath, locPath, false, null])!;
        return (schemaType, schema);
    }

    private static CS2ItemDefinitionProvider CreateProviderViaReflection(Type schemaType, object schema)
    {
        var ctor = typeof(CS2ItemDefinitionProvider).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [schemaType])!;
        return (CS2ItemDefinitionProvider)ctor.Invoke([schema]);
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class RecordingRateLimiter : ISteamMarketRateLimiter
    {
        public int ThrottleCount { get; private set; }
        public TimeSpan? LastRetryAfter { get; private set; }
        public int CurrentDelayMs => 0;
        public bool IsCircuitOpen => ThrottleCount > 0;
        public DateTime? BlockedUntilUtc => IsCircuitOpen ? DateTime.UtcNow.AddMinutes(1) : null;
        public RateLimitStatus CurrentStatus => new(IsCircuitOpen, BlockedUntilUtc, ThrottleCount, CurrentDelayMs, null);
        event Action<RateLimitStatus>? ISteamMarketRateLimiter.OnRateLimitStateChanged { add { } remove { } }
        public Task WaitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void ReportSuccess() { }
        public void ReportThrottled(TimeSpan? retryAfter = null)
        {
            ThrottleCount++;
            LastRetryAfter = retryAfter;
        }
        public void ReportError() { }
        public void Configure(int baseDelayMs, int minDelayMs, int maxDelayMs) { }
    }

    private sealed class StubItemDefinitionProvider : IItemDefinitionProvider
    {
        private readonly Dictionary<string, string> _icons = new(StringComparer.OrdinalIgnoreCase);

        public uint AppId => 730;
        public string? GetMarketHashName(uint defIndex, int paintIndex, float paintWear, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0)
            => defIndex == 7 && paintIndex == 282 ? "AK-47 | Redline (Minimal Wear)" : $"Item #{defIndex}";
        public string? GetItemName(uint defIndex) => defIndex switch
        {
            7 => "AK-47",
            1201 => "Storage Unit",
            1348 => "Sealed Graffiti",
            _ => $"Item #{defIndex}"
        };
        public string? GetItemIconPath(uint defIndex, int paintIndex, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0) => null;
        public string? GetPaintKitName(int paintIndex) => paintIndex == 282 ? "Redline" : null;
        public string? GetStickerKitName(int stickerKitId) => stickerKitId == 50 ? "Test Sticker" : null;
        public string? GetKeychainName(int keychainId) => null;
        public string? GetGraffitiTintName(int tintId) => tintId == 5 ? "Blood Red" : null;
        public string? GetRarityColor(int rarity) => "#eb4b4b";
        public string? GetQualityColor(int quality) => "#CF6A32";
        public string? GetStickerIconUrl(int stickerKitId) => null;
        public string? GetKeychainIconUrl(int keychainId) => null;
        public IReadOnlyList<ItemOriginInfo> GetItemOrigins(int paintIndex, uint defIndex, int stickerKitId = 0) => [];
        public IReadOnlyList<ContainerDropInfo> GetContainerDrops(uint defIndex) => [];
        public IReadOnlyList<WeaponInfo> GetSkinnableWeapons() => [];
        public IReadOnlyList<PaintKitInfo> GetPaintKitsForWeapon(uint defIndex) => [];
        public void PopulateIconCache(IReadOnlyDictionary<string, string> iconsByMarketHashName)
        {
            foreach (var (k, v) in iconsByMarketHashName)
                _icons.TryAdd(k, v);
        }
        public string? ResolveIconHash(string marketHashName) => _icons.GetValueOrDefault(marketHashName);
    }
}
