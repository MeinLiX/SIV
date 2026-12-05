using Microsoft.Extensions.Logging.Abstractions;
using SIV.Infrastructure.Pricing;
using System.Net;
using System.Text;
using Xunit;

namespace SIV.Tests.Pricing;

public sealed class CsgoTraderPriceFeedTests : IDisposable
{
    private readonly string _tempDir;

    public CsgoTraderPriceFeedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-csgotrader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void ParseSteamJson_FollowsFreshnessPriorityAndIgnoresInvalidValues()
    {
        var json = """
        {
            "AK-47 | Redline (Field-Tested)": { "last_24h": 18.45, "last_7d": 17.90, "last_30d": 16.50, "last_90d": 15.00 },
            "Fallback7d": { "last_24h": null, "last_7d": 5.25, "last_30d": 4.00 },
            "Fallback30d": { "last_24h": 0, "last_7d": null, "last_30d": 9.99, "last_90d": 8.00 },
            "Fallback90d": { "last_90d": 1.50 },
            "DirectNum": 3.75,
            "ZeroItem": { "last_24h": 0, "last_7d": -1 },
            "NullItem": null,
            "": { "last_24h": 10.0 }
        }
        """;

        var parsed = CsgoTraderPriceFeed.ParseSteamJson(json);

        Assert.Equal(5, parsed.Count);
        Assert.Equal(18.45m, parsed["ak-47 | redline (field-tested)"]);
        Assert.Equal(5.25m, parsed["Fallback7d"]);
        Assert.Equal(9.99m, parsed["Fallback30d"]);
        Assert.Equal(1.50m, parsed["Fallback90d"]);
        Assert.Equal(3.75m, parsed["DirectNum"]);
    }

    [Fact]
    public void ParseSteamJson_CorruptJson_ReturnsEmptyWithoutThrowing()
    {
        Assert.Empty(CsgoTraderPriceFeed.ParseSteamJson("{broken json"));
        Assert.Empty(CsgoTraderPriceFeed.ParseSteamJson("[]"));
        Assert.Empty(CsgoTraderPriceFeed.ParseSteamJson(""));
    }

    [Fact]
    public async Task EnsureLoadedAsync_DownloadsCachesAtomicallyHandles304AndOfflineFallback()
    {
        var now = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var mode = 0; // 0 = 200 OK, 1 = 304 NotModified, 2 = 503 error
        var httpCalls = 0;
        var sawIfModifiedSince = false;

        var handler = new StubHttpHandler(req =>
        {
            httpCalls++;
            if (req.Headers.IfModifiedSince.HasValue)
                sawIfModifiedSince = true;

            return mode switch
            {
                0 => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"Kilowatt Case":{"last_24h":0.85}}""", Encoding.UTF8, "application/json")
                },
                1 => new HttpResponseMessage(HttpStatusCode.NotModified),
                _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            };
        });

        using var http = new HttpClient(handler);
        using (var feed1 = new CsgoTraderPriceFeed(_tempDir, http, NullLogger<CsgoTraderPriceFeed>.Instance, () => now, TimeSpan.FromHours(6)))
        {
            Assert.True(await feed1.EnsureLoadedAsync());
            Assert.Equal(1, httpCalls);
            Assert.True(feed1.TryGetPrice("Kilowatt Case", out var price, out _));
            Assert.Equal(0.85m, price);
            Assert.False(File.Exists(Path.Combine(_tempDir, "csgotrader_steam.json.tmp")));

            // Within TTL -> served from memory, no 2nd HTTP call
            Assert.True(await feed1.EnsureLoadedAsync());
            Assert.Equal(1, httpCalls);
        }

        // Fresh compressed disk cache on new instance -> no HTTP call
        var cachedFile = Path.Combine(_tempDir, "csgotrader_steam.json.gz");
        Assert.True(File.Exists(cachedFile));
        File.SetLastWriteTimeUtc(cachedFile, now);
        using (var feed2 = new CsgoTraderPriceFeed(_tempDir, http, NullLogger<CsgoTraderPriceFeed>.Instance, () => now.AddHours(1), TimeSpan.FromHours(6)))
        {
            Assert.True(await feed2.EnsureLoadedAsync());
            Assert.Equal(1, httpCalls);
            Assert.True(feed2.TryGetPrice("Kilowatt Case", out var p2, out _));
            Assert.Equal(0.85m, p2);
        }

        // Past TTL with 304 NotModified -> sends If-Modified-Since and reuses disk cache
        mode = 1;
        using (var feed3 = new CsgoTraderPriceFeed(_tempDir, http, NullLogger<CsgoTraderPriceFeed>.Instance, () => now.AddHours(8), TimeSpan.FromHours(6)))
        {
            Assert.True(await feed3.EnsureLoadedAsync());
            Assert.Equal(2, httpCalls);
            Assert.True(sawIfModifiedSince);
            Assert.True(feed3.TryGetPrice("Kilowatt Case", out var p3, out _));
            Assert.Equal(0.85m, p3);
        }

        // Past TTL with 503 failure -> falls back to stale disk cache without throwing
        mode = 2;
        using (var feed4 = new CsgoTraderPriceFeed(_tempDir, http, NullLogger<CsgoTraderPriceFeed>.Instance, () => now.AddHours(20), TimeSpan.FromHours(6)))
        {
            Assert.True(await feed4.EnsureLoadedAsync());
            Assert.Equal(3, httpCalls);
            Assert.True(feed4.TryGetPrice("Kilowatt Case", out var p4, out _));
            Assert.Equal(0.85m, p4);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
