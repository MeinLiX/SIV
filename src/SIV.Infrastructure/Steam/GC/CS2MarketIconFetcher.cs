using Microsoft.Extensions.Logging;
using SIV.Application.Interfaces;
using SIV.Infrastructure.Http;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Throttled fallback fetcher for resolving missing CS2 item icons from Steam Community Market
/// listing render endpoints, honoring the shared <see cref="ISteamMarketRateLimiter"/>.
/// </summary>
internal sealed class CS2MarketIconFetcher
{
    private const long MaxMarketIconResponseBytes = 1024 * 1024;

    private readonly SteamWebSession _webSession;
    private readonly IItemDefinitionProvider? _itemDefs;
    private readonly ISteamMarketRateLimiter? _rateLimiter;
    private readonly ILogger _logger;

    public CS2MarketIconFetcher(
        SteamWebSession webSession,
        IItemDefinitionProvider? itemDefs,
        ISteamMarketRateLimiter? rateLimiter,
        ILogger logger)
    {
        _webSession = webSession ?? throw new ArgumentNullException(nameof(webSession));
        _itemDefs = itemDefs;
        _rateLimiter = rateLimiter;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task FetchIconsFromMarketAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        if (_itemDefs is null || marketHashNames.Count == 0)
            return;

        if (_rateLimiter?.IsCircuitOpen == true)
            return;

        var pending = marketHashNames
            .Where(mhn => !string.IsNullOrWhiteSpace(mhn) && _itemDefs.ResolveIconHash(mhn) is null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (pending.Count == 0)
            return;

        _logger.LogInformation("Fetching icons from Steam Market for {Count} items (throttled)", pending.Count);

        await _webSession.EnsureAuthenticatedAsync(ct).ConfigureAwait(false);

        for (var i = 0; i < pending.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (_rateLimiter?.IsCircuitOpen == true)
                break;

            var mhn = pending[i];
            if (_itemDefs.ResolveIconHash(mhn) is not null)
                continue;

            try
            {
                if (_rateLimiter is not null)
                    await _rateLimiter.WaitAsync(ct).ConfigureAwait(false);
                else if (i > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);

                var (iconUrl, throttled) = await FetchMarketIconAsync(mhn, ct).ConfigureAwait(false);
                if (throttled)
                    break;

                if (!string.IsNullOrEmpty(iconUrl))
                {
                    _itemDefs.PopulateIconCache(
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [mhn] = iconUrl });
                    _logger.LogDebug("Resolved icon from market for '{MHN}'", mhn);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to fetch market icon for '{MHN}'", mhn);
            }
        }
    }

    private async Task<(string? IconUrl, bool Throttled)> FetchMarketIconAsync(string mhn, CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(mhn);
        var listingUrl = $"https://steamcommunity.com/market/listings/{CS2GameDefinition.CS2AppId}/{encoded}";
        var renderUrl = $"{listingUrl}/render/?start=0&count=1&currency=1&language=english";

        using var request = new HttpRequestMessage(HttpMethod.Get, renderUrl);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Referer", listingUrl);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        using var response = await _webSession.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _rateLimiter?.ReportThrottled(RetryAfterParser.Parse(response));
            return (null, true);
        }
        if (!response.IsSuccessStatusCode)
            return (null, false);

        var json = await BoundedHttpReader.ReadStringAsync(response.Content, MaxMarketIconResponseBytes, ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
            return (null, false);

        // Steam returns HTML when auth cookies are invalid, there are no listings,
        // or the request hits an age/login gate.
        var trimmed = json.AsSpan().TrimStart();
        if (trimmed.Length > 0 && trimmed[0] == '<')
            return (null, false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !CS2WebInventoryEnricher.ReadJsonFlag(root, "success"))
            return (null, false);

        _rateLimiter?.ReportSuccess();

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Object)
            return (null, false);

        if (assets.TryGetProperty(CS2GameDefinition.CS2AppId.ToString(CultureInfo.InvariantCulture), out var app)
            && app.TryGetProperty("2", out var context)
            && context.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in context.EnumerateObject())
            {
                var icon = prop.Value.TryGetProperty("icon_url_large", out var lg) && lg.ValueKind == JsonValueKind.String
                    ? lg.GetString()
                    : null;
                icon ??= prop.Value.TryGetProperty("icon_url", out var sm) && sm.ValueKind == JsonValueKind.String
                    ? sm.GetString()
                    : null;
                if (!string.IsNullOrEmpty(icon))
                    return (icon, false);
            }
        }

        return (null, false);
    }
}
