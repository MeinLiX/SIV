using Microsoft.Extensions.Logging.Abstractions;
using SIV.Infrastructure.Pricing;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Xunit;

namespace SIV.Tests.Pricing;

public class SteamMarketPriceProviderTests
{
    [Fact]
    public async Task GetPricesAsync_ParsesLowestPriceAndUsesSingleUnauthenticatedPriceOverviewCall()
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new StubHttpMessageHandler(req =>
        {
            requests.Add(req);
            return JsonResponse(HttpStatusCode.OK, """{"success":true,"lowest_price":"$1,234.56","median_price":"$1,200.00","volume":"42"}""");
        });

        var limiter = CreateInstantLimiter();
        using var http = new HttpClient(handler);
        using var provider = new SteamMarketPriceProvider(http, limiter, 730, NullLogger<SteamMarketPriceProvider>.Instance);

        var results = await provider.GetPricesAsync(["AWP | Dragon Lore (Factory New)"]);

        Assert.Single(requests);
        var expectedQuery = "/market/priceoverview/?appid=730&currency=1&country=US&market_hash_name="
            + Uri.EscapeDataString("AWP | Dragon Lore (Factory New)");
        Assert.Contains(expectedQuery, requests[0].RequestUri!.OriginalString);

        Assert.Single(results);
        Assert.Equal(1234.56m, results[0].PriceUSD);
        Assert.Equal("steam_market", results[0].Source);
        Assert.False(results[0].IsUnavailable);
    }

    [Fact]
    public async Task GetPricesAsync_FallsBackToMedianPriceWhenLowestPriceAbsent()
    {
        var handler = new StubHttpMessageHandler(_ =>
            JsonResponse(HttpStatusCode.OK, """{"success":true,"median_price":"$19.95","volume":"3"}"""));

        using var http = new HttpClient(handler);
        using var provider = new SteamMarketPriceProvider(http, CreateInstantLimiter(), 730, NullLogger<SteamMarketPriceProvider>.Instance);

        var results = await provider.GetPricesAsync(["Rare Sticker"]);

        Assert.Single(results);
        Assert.Equal(19.95m, results[0].PriceUSD);
        Assert.False(results[0].IsUnavailable);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":false}""")]
    [InlineData(HttpStatusCode.InternalServerError, """{"success":false}""")]
    [InlineData(HttpStatusCode.OK, """{"success":true}""")]
    public async Task GetPricesAsync_UnlistedItem_ReturnsIsUnavailableTrueWithoutExtraCalls(HttpStatusCode status, string body)
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            return JsonResponse(status, body);
        });

        var limiter = CreateInstantLimiter();
        using var http = new HttpClient(handler);
        using var provider = new SteamMarketPriceProvider(http, limiter, 730, NullLogger<SteamMarketPriceProvider>.Instance);

        var results = await provider.GetPricesAsync(["Unlisted Medal"]);

        Assert.Equal(1, calls);
        Assert.Single(results);
        Assert.Null(results[0].PriceUSD);
        Assert.True(results[0].IsUnavailable);
        Assert.False(limiter.IsCircuitOpen);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "<html><body>Login required</body></html>")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Service Unavailable")]
    [InlineData(HttpStatusCode.OK, "{invalid json")]
    public async Task GetPricesAsync_TransientOrHtmlError_ReturnsIsUnavailableFalseAndReportsError(HttpStatusCode status, string body)
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html")
            };
        });

        var limiter = CreateInstantLimiter();
        var initialDelay = limiter.CurrentDelayMs;
        using var http = new HttpClient(handler);
        using var provider = new SteamMarketPriceProvider(http, limiter, 730, NullLogger<SteamMarketPriceProvider>.Instance);

        var results = await provider.GetPricesAsync(["AK-47 | Redline (Field-Tested)"]);

        Assert.Equal(1, calls);
        Assert.Single(results);
        Assert.Null(results[0].PriceUSD);
        Assert.False(results[0].IsUnavailable);
        Assert.True(limiter.CurrentDelayMs > initialDelay);
    }

    [Fact]
    public async Task GetPricesAsync_Http429WithRetryAfter_TripsRateLimiterAndThrowsTooManyRequests()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var limiter = new AdaptiveRateLimiter(
            initialDelayMs: 2500,
            minDelayMs: 2500,
            maxDelayMs: 30000,
            utcNow: () => now,
            delayAsync: (_, _) => Task.CompletedTask);

        var handler = new StubHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return resp;
        });

        using var http = new HttpClient(handler);
        using var provider = new SteamMarketPriceProvider(http, limiter, 730, NullLogger<SteamMarketPriceProvider>.Instance);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.GetPricesAsync(["Kilowatt Case"]));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.True(limiter.IsCircuitOpen);
        Assert.Equal(now.AddSeconds(90), limiter.BlockedUntilUtc);
    }

    private static AdaptiveRateLimiter CreateInstantLimiter() =>
        new(
            initialDelayMs: 2000,
            minDelayMs: 2000,
            maxDelayMs: 30000,
            delayAsync: (_, _) => Task.CompletedTask);

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
