using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Infrastructure.Cache;
using SIV.Infrastructure.Caching;
using SIV.Infrastructure.Persistence;
using SIV.Infrastructure.Pricing;
using SIV.Infrastructure.Settings;
using SIV.Infrastructure.Steam.GC;
using SIV.Infrastructure.Storage;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using Xunit;

namespace SIV.Tests.Infrastructure;

public sealed class InfraCachingM2Tests : IDisposable
{
    private static readonly byte[] ValidPngBytes =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];

    private readonly string _tempDir;

    public InfraCachingM2Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-infra-m2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task ConditionalHttpFileCache_ETag304GzipRoundtripAndLegacyPlainFallback()
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var httpCalls = 0;
        string? observedIfNoneMatch = null;
        DateTimeOffset? observedIms = null;
        var parserCalls = 0;

        var handler = new StubHttpHandler(req =>
        {
            httpCalls++;
            if (req.Headers.TryGetValues("If-None-Match", out var etags))
                observedIfNoneMatch = etags.FirstOrDefault();
            observedIms = req.Headers.IfModifiedSince;

            if (httpCalls == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"key":"value-1"}""", Encoding.UTF8, "application/json")
                };
                resp.Headers.ETag = new EntityTagHeaderValue("\"etag-v1\"");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });

        async Task<string?> ParseTextAsync(Stream stream, CancellationToken ct)
        {
            Interlocked.Increment(ref parserCalls);
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var text = await reader.ReadToEndAsync(ct);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        using var http = new HttpClient(handler);
        using var cache = new ConditionalHttpFileCache();

        // Seed an old uncompressed legacy file to confirm it gets cleaned up after .gz download.
        var legacyPlain = Path.Combine(_tempDir, "sample.json");
        await File.WriteAllTextAsync(legacyPlain, """{"legacy":true}""");

        // Legacy plain file should be readable via fallback before any .gz exists.
        var legacyRead = await ConditionalHttpFileCache.TryReadCachedAsync(
            _tempDir,
            "sample.json",
            ParseTextAsync,
            TimeSpan.FromHours(1),
            () => now);
        Assert.True(legacyRead.Found);
        Assert.Equal("""{"legacy":true}""", legacyRead.Value);

        // Fetch 200 OK -> persists compressed .gz + .meta.json and removes legacy plain file.
        var fetch1 = await cache.FetchAndCacheAsync(
            http,
            "https://example.test/sample.json",
            _tempDir,
            "sample.json",
            1024 * 1024,
            ParseTextAsync,
            utcNow: () => now);

        Assert.Equal(ConditionalFetchOutcome.Downloaded, fetch1.Outcome);
        Assert.Equal("""{"key":"value-1"}""", fetch1.Value);
        Assert.True(File.Exists(ConditionalHttpFileCache.GetCompressedPath(_tempDir, "sample.json")));
        Assert.True(File.Exists(ConditionalHttpFileCache.GetMetadataPath(_tempDir, "sample.json")));
        Assert.False(File.Exists(legacyPlain));

        // Fresh read from .gz succeeds.
        var gzRead = await ConditionalHttpFileCache.TryReadCachedAsync(
            _tempDir,
            "sample.json",
            ParseTextAsync,
            TimeSpan.FromHours(6),
            () => now.AddHours(1));
        Assert.True(gzRead.Found);
        Assert.True(gzRead.IsFresh);
        Assert.Equal("""{"key":"value-1"}""", gzRead.Value);

        // Revalidate past TTL -> 304 Not Modified sends ETag + IMS and reuses in-memory value with 0 disk parse!
        var parserCallsBefore304 = parserCalls;
        var inMemory = fetch1.Value;
        var fetch2 = await cache.FetchAndCacheAsync(
            http,
            "https://example.test/sample.json",
            _tempDir,
            "sample.json",
            1024 * 1024,
            ParseTextAsync,
            hasExistingInMemoryValue: true,
            getInMemoryValue: () => inMemory,
            utcNow: () => now.AddHours(10));

        Assert.Equal(ConditionalFetchOutcome.NotModified, fetch2.Outcome);
        Assert.Same(inMemory, fetch2.Value);
        Assert.Equal("\"etag-v1\"", observedIfNoneMatch);
        Assert.NotNull(observedIms);
        Assert.Equal(parserCallsBefore304, parserCalls); // 0 disk reads / 0 re-parse on 304!

        var stats = ConditionalHttpFileCache.GetEntryStats(_tempDir, "sample.json");
        Assert.Equal(1, stats.EntryCount);
        Assert.True(stats.SizeBytes > 0);

        ConditionalHttpFileCache.DeleteEntry(_tempDir, "sample.json");
        Assert.Equal(0, ConditionalHttpFileCache.GetEntryStats(_tempDir, "sample.json").EntryCount);
    }

    [Fact]
    public async Task CsgoTraderPriceFeed_SupportsLegacyPlainJsonNestedObjectsAndClear()
    {
        var now = new DateTime(2026, 6, 2, 10, 0, 0, DateTimeKind.Utc);
        var legacyJson = """
        {
            "★ Karambit | Doppler (Factory New)": {
                "last_24h": 1500.50,
                "doppler": { "Phase 1": 1450.00, "Ruby": 9999.00 },
                "last_7d": 1480.00
            },
            "AK-47 | Slate (Field-Tested)": {
                "last_24h": null,
                "price": 3.45
            }
        }
        """;

        var plainPath = Path.Combine(_tempDir, "csgotrader_steam.json");
        await File.WriteAllTextAsync(plainPath, legacyJson);
        File.SetLastWriteTimeUtc(plainPath, now);

        var httpCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            httpCalls++;
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });

        using var http = new HttpClient(handler);
        using var feed = new CsgoTraderPriceFeed(
            _tempDir,
            http,
            NullLogger<CsgoTraderPriceFeed>.Instance,
            () => now.AddMinutes(30),
            TimeSpan.FromHours(6));

        Assert.True(await feed.EnsureLoadedAsync());
        Assert.Equal(0, httpCalls);
        Assert.True(feed.TryGetPrice("★ Karambit | Doppler (Factory New)", out var dopplerPrice, out _));
        Assert.Equal(1500.50m, dopplerPrice); // Nested doppler object must NOT clobber outer price
        Assert.True(feed.TryGetPrice("AK-47 | Slate (Field-Tested)", out var slatePrice, out _));
        Assert.Equal(3.45m, slatePrice);
        Assert.True(feed.GetStats().SizeBytes > 0);

        await feed.ClearAsync();
        Assert.False(feed.IsLoaded);
        Assert.Equal(0, feed.GetStats().SizeBytes);
    }

    [Fact]
    public async Task CS2IconIndex_CompressesCacheHandles304AndClearStats()
    {
        var json = """
        {
            "econ/stickers/test_sticker": "https://community.akamai.steamstatic.com/economy/image/sticker-ok",
            "econ/stickers/bad_host": "https://evil.example/bad.png",
            "econ/nested_skip": { "ignored": [1, 2, 3] },
            "econ/default_generated/weapon_ak47_cu_ak47_cobra_light": "https://community.akamai.steamstatic.com/economy/image/ak-ok"
        }
        """;

        var httpCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            httpCalls++;
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            resp.Headers.ETag = new EntityTagHeaderValue("\"icons-v1\"");
            return resp;
        });

        using var http = new HttpClient(handler);
        var ctor = typeof(CS2IconIndex).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string), typeof(HttpClient), typeof(Func<DateTime>)]);
        Assert.NotNull(ctor);

        using var index = (CS2IconIndex)ctor!.Invoke([_tempDir, http, null]);
        await index.EnsureLoadedAsync();

        Assert.Equal(1, httpCalls);
        Assert.True(index.IsLoaded);
        Assert.Equal(2, index.EntryCount);
        Assert.True(index.TryGetStickerIconUrl("test_sticker", out var stickerUrl));
        Assert.Equal("https://community.akamai.steamstatic.com/economy/image/sticker-ok", stickerUrl);
        Assert.False(index.TryGetStickerIconUrl("bad_host", out _));
        Assert.True(index.TryGetWeaponSkinIconUrl("weapon_ak47", "cu_ak47_cobra", out var skinUrl));
        Assert.Equal("https://community.akamai.steamstatic.com/economy/image/ak-ok", skinUrl);
        Assert.True(File.Exists(Path.Combine(_tempDir, "cs2_images.json.gz")));
        Assert.True(index.GetStats().SizeBytes > 0);

        await index.ClearAsync();
        Assert.False(index.IsLoaded);
        Assert.Equal(0, index.GetStats().SizeBytes);
    }

    [Fact]
    public async Task IconCacheService_BlocksUntrustedRedirectSelfHealsExternalDeleteAndClears()
    {
        var redirectedEvilUrl = "https://community.fastly.steamstatic.com/economy/image/redir/256x256";
        var validUrl = "https://community.fastly.steamstatic.com/economy/image/valid/256x256";
        var evilHostHit = false;

        var handler = new StubHttpHandler(req =>
        {
            var uri = req.RequestUri!.AbsoluteUri;
            if (uri.Contains("evil.example", StringComparison.OrdinalIgnoreCase))
            {
                evilHostHit = true;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ValidPngBytes) };
            }

            if (uri == redirectedEvilUrl)
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://evil.example/hijack.png");
                return r;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ValidPngBytes) };
        });

        using var http = new HttpClient(handler);
        using var settings = new JsonSettingsService(_tempDir) { EnableIconCache = true };

        var ctor = typeof(IconCacheService).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string), typeof(ISettingsService), typeof(Microsoft.Extensions.Logging.ILogger<IconCacheService>), typeof(HttpClient), typeof(long), typeof(int)]);
        Assert.NotNull(ctor);

        using var cache = (IconCacheService)ctor!.Invoke([_tempDir, settings, NullLogger<IconCacheService>.Instance, http, 1024L * 1024L, 100]);

        cache.QueueForCaching(redirectedEvilUrl);
        cache.QueueForCaching(validUrl);

        string? cachedPath = null;
        var deadline = Environment.TickCount64 + 3000;
        while (cachedPath is null && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
            cachedPath = cache.GetCachedPath(validUrl);
        }

        Assert.NotNull(cachedPath);
        Assert.True(File.Exists(cachedPath));
        Assert.Null(cache.GetCachedPath(redirectedEvilUrl));
        Assert.False(evilHostHit);

        var stats = await cache.GetStatsAsync();
        Assert.Equal(1, stats.EntryCount);
        Assert.Equal(ValidPngBytes.Length, stats.SizeBytes);

        // External deletion on disk must self-heal on next GetCachedPath lookup.
        File.Delete(cachedPath);
        Assert.Null(cache.GetCachedPath(validUrl));

        // Re-cache and clear via ClearAsync.
        cache.QueueForCaching(validUrl);
        deadline = Environment.TickCount64 + 3000;
        while (cache.GetCachedPath(validUrl) is null && Environment.TickCount64 < deadline)
            await Task.Delay(15);
        Assert.NotNull(cache.GetCachedPath(validUrl));

        await cache.ClearAsync();
        Assert.Null(cache.GetCachedPath(validUrl));
        Assert.Equal(0, (await cache.GetStatsAsync()).EntryCount);
    }

    [Fact]
    public async Task PriceRepository_HandlesConcurrentImmediateWritesPruneClearStatsAndUpdatedAtIndex()
    {
        var paths = new AppDataPaths(_tempDir);
        paths.EnsureBaseDirectories();

        using var repo = new PriceRepository(paths);
        repo.Initialize();

        // Verify IX_Prices_UpdatedAt index exists.
        await using (var checkConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
        {
            await checkConn.OpenAsync();
            await using var idxCmd = checkConn.CreateCommand();
            idxCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_Prices_UpdatedAt';";
            var idxCount = Convert.ToInt32(await idxCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.Equal(1, idxCount);
        }

        // Concurrent batch writes under WAL + BEGIN IMMEDIATE must succeed without SQLITE_BUSY.
        var oldTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var freshTime = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        var writers = Enumerable.Range(0, 6).Select(worker => Task.Run(async () =>
        {
            var batch = Enumerable.Range(0, 25).Select(i => new Price
            {
                MarketHashName = $"Item-W{worker}-{i}",
                PriceUSD = 1.00m + i,
                Source = "steam_market",
                RequestUrl = "https://steamcommunity.com/test",
                UpdatedAt = i % 2 == 0 ? oldTime : freshTime
            }).ToList();

            await repo.UpsertPricesAsync(batch);
        }));

        await Task.WhenAll(writers);

        var statsBefore = await repo.GetStatsAsync();
        Assert.Equal(150, statsBefore.EntryCount);
        Assert.True(statsBefore.SizeBytes > 0);

        // Prune items older than 2026-03-01 -> deletes all even items (6 * 13 = 78).
        var pruned = await repo.PruneOlderThanAsync(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(78, pruned);
        Assert.Equal(72, (await repo.GetStatsAsync()).EntryCount);

        var cleared = await repo.ClearAllAsync();
        Assert.Equal(72, cleared);
        Assert.Equal(0, (await repo.GetStatsAsync()).EntryCount);
    }

    [Fact]
    public async Task CacheManagementService_ReportsStatsClearsPerScopeAndNotifiesSubscribers()
    {
        var paths = new AppDataPaths(_tempDir);
        paths.EnsureBaseDirectories();
        Directory.CreateDirectory(paths.IconCacheDir);

        using var settings = new JsonSettingsService(paths) { EnableIconCache = true };
        using var repo = new PriceRepository(paths);
        repo.Initialize();
        await repo.UpsertPriceAsync(new Price
        {
            MarketHashName = "Kilowatt Case",
            PriceUSD = 0.85m,
            Source = "steam_market",
            UpdatedAt = DateTime.UtcNow
        });

        await File.WriteAllBytesAsync(Path.Combine(paths.IconCacheDir, "test_icon.png"), ValidPngBytes);
        await File.WriteAllTextAsync(Path.Combine(paths.CacheDir, "csgotrader_steam.json"), """{"Kilowatt Case":{"last_24h":0.85}}""");
        await File.WriteAllTextAsync(Path.Combine(paths.CacheDir, "cs2_images.json"), """{"econ/a":"https://cdn.steamstatic.com/a.png"}""");
        await File.WriteAllTextAsync(Path.Combine(paths.CacheDir, "csgo_english.txt"), "\"lang\"{}");
        await File.WriteAllTextAsync(Path.Combine(paths.CacheDir, "steam.inf"), "ClientVersion=2000202");

        using var stubHttp = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var iconCtor = typeof(IconCacheService).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string), typeof(ISettingsService), typeof(Microsoft.Extensions.Logging.ILogger<IconCacheService>), typeof(HttpClient), typeof(long), typeof(int)])!;
        using var iconCache = (IconCacheService)iconCtor.Invoke([paths.RootDir, settings, NullLogger<IconCacheService>.Instance, stubHttp, 1024L * 1024L, 100]);

        using var bulkFeed = new CsgoTraderPriceFeed(paths.CacheDir, stubHttp, NullLogger<CsgoTraderPriceFeed>.Instance);
        var idxCtor = typeof(CS2IconIndex).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string), typeof(HttpClient), typeof(Func<DateTime>)])!;
        using var iconIndex = (CS2IconIndex)idxCtor.Invoke([paths.CacheDir, stubHttp, null]);

        var mgr = new CacheManagementService(
            paths,
            iconCache,
            repo,
            bulkFeed,
            iconIndex,
            NullLogger<CacheManagementService>.Instance);

        var initial = await mgr.GetStatsAsync();
        Assert.Equal(1, initial.Icons.EntryCount);
        Assert.True(initial.Icons.SizeBytes > 0);
        Assert.Equal(1, initial.Prices.EntryCount);
        Assert.True(initial.Prices.SizeBytes > 0);
        Assert.Equal(3, initial.Metadata.EntryCount);
        Assert.True(initial.Metadata.SizeBytes > 0);
        Assert.Equal(initial.Icons.SizeBytes + initial.Prices.SizeBytes + initial.Metadata.SizeBytes, initial.TotalSizeBytes);

        var notified = new List<CacheScope>();
        mgr.CacheCleared += _ => throw new InvalidOperationException("throwing listener must not block others");
        mgr.CacheCleared += notified.Add;

        await mgr.ClearAsync(CacheScope.Icons);
        Assert.Equal(0, (await mgr.GetStatsAsync()).Icons.EntryCount);
        Assert.Equal(1, (await mgr.GetStatsAsync()).Prices.EntryCount);

        await mgr.ClearAsync(CacheScope.Prices);
        Assert.Equal(0, (await mgr.GetStatsAsync()).Prices.EntryCount);
        Assert.False(File.Exists(Path.Combine(paths.CacheDir, "csgotrader_steam.json")));
        Assert.Equal(3, (await mgr.GetStatsAsync()).Metadata.EntryCount);

        await mgr.ClearAsync(CacheScope.Metadata);
        Assert.Equal(0, (await mgr.GetStatsAsync()).Metadata.EntryCount);
        Assert.False(File.Exists(Path.Combine(paths.CacheDir, "csgo_english.txt")));
        Assert.False(File.Exists(Path.Combine(paths.CacheDir, "steam.inf")));

        await mgr.ClearAsync(CacheScope.All);
        Assert.Equal(new[] { CacheScope.Icons, CacheScope.Prices, CacheScope.Metadata, CacheScope.All }, notified);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
