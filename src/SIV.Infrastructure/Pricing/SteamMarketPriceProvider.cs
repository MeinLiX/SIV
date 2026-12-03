using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Games;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace SIV.Infrastructure.Pricing;

public sealed class SteamMarketPriceProvider : IPriceProvider, IDisposable
{
    private const long MaxPriceOverviewResponseBytes = 256 * 1024;
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36 Edg/149.0.0.0";

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ISteamMarketRateLimiter _rateLimiter;
    private readonly ILogger<SteamMarketPriceProvider> _logger;
    private readonly uint _appId;

    public string SourceName => "steam_market";

    public SteamMarketPriceProvider(
        ISteamMarketRateLimiter rateLimiter,
        IGameDefinition gameDefinition,
        ILogger<SteamMarketPriceProvider> logger)
        : this(CreateDedicatedHttpClient(), ownsHttpClient: true, rateLimiter, gameDefinition.AppId, logger)
    {
    }

    public SteamMarketPriceProvider(
        HttpClient httpClient,
        ISteamMarketRateLimiter rateLimiter,
        uint appId,
        ILogger<SteamMarketPriceProvider> logger)
        : this(httpClient, ownsHttpClient: false, rateLimiter, appId, logger)
    {
    }

    private SteamMarketPriceProvider(
        HttpClient httpClient,
        bool ownsHttpClient,
        ISteamMarketRateLimiter rateLimiter,
        uint appId,
        ILogger<SteamMarketPriceProvider> logger)
    {
        _http = httpClient;
        _ownsHttpClient = ownsHttpClient;
        _rateLimiter = rateLimiter;
        _appId = appId;
        _logger = logger;
    }

    public async Task<IReadOnlyList<PriceResult>> GetPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        if (marketHashNames.Count == 0)
            return [];

        var results = new List<PriceResult>(marketHashNames.Count);
        foreach (var name in marketHashNames)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await FetchPriceOverviewAsync(name, ct).ConfigureAwait(false));
        }
        return results;
    }

    /// <summary>
    /// Queries Steam's lightweight unauthenticated <c>/market/priceoverview/</c> endpoint (single HTTP call).
    /// Distinguishes confirmed unlisted/non-marketable responses (<see cref="PriceResult.IsUnavailable"/> = true)
    /// from transient server/network errors (<see cref="PriceResult.IsUnavailable"/> = false) and HTTP 429 rate limits.
    /// </summary>
    private async Task<PriceResult> FetchPriceOverviewAsync(string name, CancellationToken ct)
    {
        await _rateLimiter.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var encoded = Uri.EscapeDataString(name);
            var url = $"https://steamcommunity.com/market/priceoverview/?appid={_appId}&currency=1&country=US&market_hash_name={encoded}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher
            };
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = ParseRetryAfter(resp);
                _rateLimiter.ReportThrottled(retryAfter);
                throw new HttpRequestException(
                    retryAfter.HasValue
                        ? $"Steam Market rate limited (Retry-After: {(int)retryAfter.Value.TotalSeconds}s)"
                        : "Steam Market rate limited",
                    null,
                    HttpStatusCode.TooManyRequests);
            }

            var body = await BoundedHttpReader.ReadStringAsync(resp.Content, MaxPriceOverviewResponseBytes, ct)
                .ConfigureAwait(false);

            // Steam returns HTTP 500 with {"success":false} when an item does not exist on the market.
            if (resp.StatusCode == HttpStatusCode.InternalServerError && !IsHtml(body) && TryParseJsonFailure(body))
            {
                _rateLimiter.ReportSuccess();
                return new PriceResult(name, null, SourceName, DateTime.UtcNow, IsUnavailable: true);
            }

            if (!resp.IsSuccessStatusCode)
            {
                _rateLimiter.ReportError();
                return new PriceResult(name, null, null, IsUnavailable: false);
            }

            if (IsHtml(body))
            {
                _rateLimiter.ReportError();
                _logger.LogDebug("Priceoverview returned HTML for '{Name}'", name);
                return new PriceResult(name, null, null, IsUnavailable: false);
            }

            return ParsePriceOverview(name, body);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _rateLimiter.ReportError();
            _logger.LogDebug(ex, "Priceoverview fetch failed for '{Name}'", name);
            return new PriceResult(name, null, null, IsUnavailable: false);
        }
    }

    private PriceResult ParsePriceOverview(string name, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                _rateLimiter.ReportError();
                return new PriceResult(name, null, null, IsUnavailable: false);
            }

            if (!IsSuccess(root))
            {
                // Valid JSON {"success":false} indicates item is not listed on the Steam Market.
                _rateLimiter.ReportSuccess();
                return new PriceResult(name, null, SourceName, DateTime.UtcNow, IsUnavailable: true);
            }

            decimal? price = null;
            if (root.TryGetProperty("lowest_price", out var lp) && lp.ValueKind == JsonValueKind.String)
                price = ParsePriceText(lp.GetString());

            if (price is null && root.TryGetProperty("median_price", out var mp) && mp.ValueKind == JsonValueKind.String)
                price = ParsePriceText(mp.GetString());

            _rateLimiter.ReportSuccess();

            if (price.HasValue)
                return new PriceResult(name, price.Value, SourceName, DateTime.UtcNow, IsUnavailable: false);

            // {"success":true} with neither lowest_price nor median_price means 0 listings & no recent sales.
            return new PriceResult(name, null, SourceName, DateTime.UtcNow, IsUnavailable: true);
        }
        catch (JsonException ex)
        {
            _rateLimiter.ReportError();
            _logger.LogDebug(ex, "Failed to parse priceoverview JSON for '{Name}'", name);
            return new PriceResult(name, null, null, IsUnavailable: false);
        }
    }

    private static HttpClient CreateDedicatedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 2
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        return client;
    }

    internal static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
            return null;

        if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;

        if (retryAfter.Date is { } date)
        {
            var diff = date - DateTimeOffset.UtcNow;
            if (diff > TimeSpan.Zero)
                return diff;
        }

        return null;
    }

    private static bool TryParseJsonFailure(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("success", out _)
                && !IsSuccess(doc.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsHtml(string body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        var span = body.AsSpan().TrimStart();
        return span.Length > 0 && span[0] == '<';
    }

    internal static decimal? ParsePriceText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = new string(raw.Where(c => char.IsDigit(c) || c == '.').ToArray());
        return decimal.TryParse(cleaned, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var val) && val > 0
            ? val
            : null;
    }

    private static bool IsSuccess(JsonElement root)
    {
        if (!root.TryGetProperty("success", out var success))
            return false;

        return success.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => success.TryGetInt32(out var n) && n == 1,
            _ => false
        };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }
}
