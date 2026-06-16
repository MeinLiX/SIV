using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Games;
using SIV.Infrastructure.Steam;
using System.Net;
using System.Text.Json;

namespace SIV.Infrastructure.Pricing;

public sealed class SteamMarketPriceProvider : IPriceProvider
{
    private readonly SteamWebSession _session;
    private readonly IItemDefinitionProvider? _itemDefs;
    private readonly ILogger<SteamMarketPriceProvider> _logger;
    private readonly uint _appId;

    public string SourceName => "steam_market";

    public SteamMarketPriceProvider(
        SteamWebSession session,
        IGameDefinition gameDefinition,
        IEnumerable<IItemDefinitionProvider> itemDefs,
        ILogger<SteamMarketPriceProvider> logger)
    {
        _session = session;
        _appId = gameDefinition.AppId;
        _itemDefs = itemDefs.FirstOrDefault(d => d.AppId == _appId);
        _logger = logger;
    }

    public async Task<IReadOnlyList<PriceResult>> GetPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        await _session.EnsureAuthenticatedAsync(ct).ConfigureAwait(false);

        var results = new List<PriceResult>(marketHashNames.Count);
        foreach (var name in marketHashNames)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await FetchOneAsync(name, ct).ConfigureAwait(false));
        }
        return results;
    }

    /// <summary>
    /// Tries the authenticated <c>/render/</c> endpoint first (price + icon in one call).
    /// Falls back to the simpler <c>priceoverview</c> endpoint if the render call returns
    /// HTML (login/CAPTCHA redirect, no listings, restricted item) or no price.
    /// </summary>
    private async Task<PriceResult> FetchOneAsync(string name, CancellationToken ct)
    {
        var renderResult = await TryRenderAsync(name, ct).ConfigureAwait(false);
        if (renderResult?.PriceUSD is not null)
            return renderResult;

        return await PriceOverviewAsync(name, ct).ConfigureAwait(false);
    }

    private async Task<PriceResult?> TryRenderAsync(string name, CancellationToken ct)
    {
        try
        {
            var encoded = Uri.EscapeDataString(name);
            var listingUrl = $"https://steamcommunity.com/market/listings/{_appId}/{encoded}";
            var renderUrl = $"{listingUrl}/render/?query=&start=0&count=10&country=US&language=english&currency=1";

            using var req = new HttpRequestMessage(HttpMethod.Get, renderUrl);
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            req.Headers.TryAddWithoutValidation("Referer", listingUrl);
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

            using var resp = await _session.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                throw new HttpRequestException("Steam Market rate limited", null, HttpStatusCode.TooManyRequests);

            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // Steam returns HTML when the session cookie is invalid (wrong token audience),
            // the item has no active listings, or it hits a CAPTCHA/age gate.
            if (IsHtml(body))
            {
                _logger.LogDebug("Render returned HTML for '{Name}' — falling back to priceoverview", name);
                return null;
            }

            return ParseRender(name, body);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Render fetch failed for '{Name}'", name);
            return null;
        }
    }

    private async Task<PriceResult> PriceOverviewAsync(string name, CancellationToken ct)
    {
        try
        {
            var encoded = Uri.EscapeDataString(name);
            var url = $"https://steamcommunity.com/market/priceoverview/?appid={_appId}&currency=1&market_hash_name={encoded}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "*/*");

            using var resp = await _session.Client.SendAsync(req, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                throw new HttpRequestException("Steam Market rate limited", null, HttpStatusCode.TooManyRequests);

            if (!resp.IsSuccessStatusCode)
                return new PriceResult(name, null, null);

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (IsHtml(body))
                return new PriceResult(name, null, null);

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!IsSuccess(root))
                return new PriceResult(name, null, null);

            if (root.TryGetProperty("lowest_price", out var lp))
            {
                var price = ParsePriceText(lp.GetString());
                return new PriceResult(name, price, price.HasValue ? SourceName : null);
            }

            return new PriceResult(name, null, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Priceoverview fetch failed for '{Name}'", name);
            return new PriceResult(name, null, null);
        }
    }

    private PriceResult ParseRender(string name, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object || !IsSuccess(root))
                return new PriceResult(name, null, null);

            var price = ExtractLowestPrice(root);
            var icon = ExtractIconUrl(root);

            if (icon is not null && _itemDefs is not null)
            {
                _itemDefs.PopulateIconCache(
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [name] = icon });
            }

            return new PriceResult(name, price, price.HasValue ? SourceName : null, IconUrl: icon);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Failed to parse render JSON for '{Name}'", name);
            return new PriceResult(name, null, null);
        }
    }

    private static bool IsHtml(string body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        var span = body.AsSpan().TrimStart();
        return span.Length > 0 && span[0] == '<';
    }

    private static decimal? ParsePriceText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        // Strip currency symbols; keep digits and the decimal point only.
        var cleaned = new string(raw.Where(c => char.IsDigit(c) || c == '.').ToArray());
        return decimal.TryParse(cleaned, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var val) && val > 0 ? val : null;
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

    private static decimal? ExtractLowestPrice(JsonElement root)
    {
        if (!root.TryGetProperty("listinginfo", out var listings) || listings.ValueKind != JsonValueKind.Object)
            return null;

        decimal? lowest = null;
        foreach (var listing in listings.EnumerateObject())
        {
            if (listing.Value.ValueKind != JsonValueKind.Object)
                continue;

            var priceCents = GetLong(listing.Value, "converted_price") ?? GetLong(listing.Value, "price");
            if (priceCents is null)
                continue;

            var feeCents = GetLong(listing.Value, "converted_fee") ?? GetLong(listing.Value, "fee") ?? 0;
            var total = (priceCents.Value + feeCents) / 100m;
            if (total <= 0)
                continue;

            if (lowest is null || total < lowest)
                lowest = total;
        }

        return lowest;
    }

    private string? ExtractIconUrl(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out var assets)
            || assets.ValueKind != JsonValueKind.Object
            || !assets.TryGetProperty(_appId.ToString(), out var app)
            || app.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var context in app.EnumerateObject())
        {
            if (context.Value.ValueKind != JsonValueKind.Object)
                continue;

            foreach (var asset in context.Value.EnumerateObject())
            {
                var icon = GetString(asset.Value, "icon_url_large") ?? GetString(asset.Value, "icon_url");
                if (!string.IsNullOrEmpty(icon))
                    return icon;
            }
        }

        return null;
    }

    private static long? GetLong(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var n) => n,
            JsonValueKind.String when long.TryParse(value.GetString(), out var s) => s,
            _ => null
        };
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
