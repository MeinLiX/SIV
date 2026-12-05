using Microsoft.Extensions.Logging;
using SIV.Application.Interfaces;
using SIV.Application.Validation;
using SIV.Domain.Entities;
using SIV.Infrastructure.Http;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Enriches GC inventory and casket items using Steam Community's paginated inventory Web API,
/// maintaining an immutable <c>volatile</c> snapshot for lock-free cross-thread casket reads,
/// resilient pagination (cursor loop guard, bool/int flag parsing, transient retry, partial-page retention),
/// HTML sticker/charm icon extraction, and variant-keyed <see cref="ShareIconsByDefIndex"/>.
/// </summary>
public sealed partial class CS2WebInventoryEnricher
{
    private const long MaxWebApiInventoryPageBytes = 20L * 1024 * 1024;
    private const long MaxWebApiCountBytes = 256 * 1024;
    private const int MaxPages = 20;

    private sealed record WebApiItemData(
        string IconUrl,
        bool Tradable,
        bool Marketable,
        bool CanFetchMarketPrice,
        bool IsTemporaryTradeLock,
        string? MarketHashName = null);

    private sealed record WebApiSnapshot(
        Dictionary<string, WebApiItemData> ByMarketHashName,
        Dictionary<string, WebApiItemData> ByBaseName);

    private readonly SteamWebSession? _webSession;
    private readonly HttpClient _http;
    private readonly IItemDefinitionProvider? _itemDefs;
    private readonly CS2InventoryItemMapper _mapper;
    private readonly ISteamMarketRateLimiter? _rateLimiter;
    private readonly ILogger _logger;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delayAsync;

    private volatile WebApiSnapshot? _snapshot;

    public CS2WebInventoryEnricher(
        SteamWebSession webSession,
        IItemDefinitionProvider? itemDefs,
        CS2InventoryItemMapper mapper,
        ISteamMarketRateLimiter? rateLimiter,
        ILogger logger)
        : this(
            webSession ?? throw new ArgumentNullException(nameof(webSession)),
            webSession.Client,
            itemDefs,
            mapper,
            rateLimiter,
            logger,
            delayAsync: null)
    {
    }

    public CS2WebInventoryEnricher(
        HttpClient httpClient,
        IItemDefinitionProvider? itemDefs,
        CS2InventoryItemMapper mapper,
        ISteamMarketRateLimiter? rateLimiter,
        ILogger logger,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
        : this(null, httpClient ?? throw new ArgumentNullException(nameof(httpClient)), itemDefs, mapper, rateLimiter, logger, delayAsync)
    {
    }

    private CS2WebInventoryEnricher(
        SteamWebSession? webSession,
        HttpClient httpClient,
        IItemDefinitionProvider? itemDefs,
        CS2InventoryItemMapper mapper,
        ISteamMarketRateLimiter? rateLimiter,
        ILogger logger,
        Func<TimeSpan, CancellationToken, Task>? delayAsync)
    {
        _webSession = webSession;
        _http = httpClient;
        _itemDefs = itemDefs;
        _mapper = mapper ?? throw new ArgumentNullException(nameof(mapper));
        _rateLimiter = rateLimiter;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _delayAsync = delayAsync;
    }

    public void Clear() => _snapshot = null;

    public async Task EnrichFromWebApiAsync(ulong steamId64, List<InventoryItem> items, CancellationToken ct)
    {
        try
        {
            var (byAssetId, byMarketHashName, byBaseName) = await FetchWebApiInventoryDataAsync(steamId64, ct)
                .ConfigureAwait(false);

            var snapshot = new WebApiSnapshot(byMarketHashName, byBaseName);
            _snapshot = snapshot;

            if (_itemDefs is not null)
            {
                var iconCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (mhn, data) in byMarketHashName)
                {
                    if (!string.IsNullOrEmpty(data.IconUrl))
                        iconCache.TryAdd(mhn, data.IconUrl);
                }
                foreach (var (baseName, data) in byBaseName)
                {
                    if (!string.IsNullOrEmpty(data.IconUrl))
                        iconCache.TryAdd(baseName, data.IconUrl);
                }
                _itemDefs.PopulateIconCache(iconCache);
            }

            var enrichedIcons = 0;
            var enrichedFlags = 0;
            var unmatchedCount = 0;
            foreach (var item in items)
            {
                var resolved = ResolveWebApiData(item, snapshot, byAssetId);
                if (resolved is null)
                {
                    unmatchedCount++;
                    continue;
                }

                var (data, isExactMatch) = resolved.Value;
                if (isExactMatch && !string.IsNullOrWhiteSpace(data.MarketHashName))
                    item.MarketHashName = data.MarketHashName;

                if (!string.IsNullOrEmpty(data.IconUrl))
                {
                    item.IconUrl = data.IconUrl;
                    enrichedIcons++;
                }

                item.Tradable = data.Tradable;
                item.Marketable = data.Marketable;
                item.CanFetchMarketPrice = !_mapper.IsItemNonMarketable(item.DefIndex, item.PaintIndex, item.Quality, item.IsCasket)
                    && (item.CanFetchMarketPrice || data.CanFetchMarketPrice);
                item.IsTemporaryTradeLock = item.IsTemporaryTradeLock || data.IsTemporaryTradeLock;
                enrichedFlags++;
            }

            ShareIconsByDefIndex(items);

            _logger.LogInformation(
                "Enriched {Icons} icons and {Flags}/{Total} tradable/marketable flags from Steam web API ({Unmatched} unmatched)",
                enrichedIcons, enrichedFlags, items.Count, unmatchedCount);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enrich from Steam web API — icons and flags may be inaccurate");
        }
    }

    public void EnrichItemsFromCachedWebApi(List<InventoryItem> items, HashSet<ulong>? nonTradableIds = null)
    {
        var snapshot = _snapshot;
        var enriched = 0;
        var defaulted = 0;

        foreach (var item in items)
        {
            var isNonMarketable = (nonTradableIds?.Contains(item.Id) == true)
                || _mapper.IsItemNonMarketable(item.DefIndex, item.PaintIndex, item.Quality, item.IsCasket);

            if (string.IsNullOrEmpty(item.MarketHashName))
            {
                if (isNonMarketable)
                    item.CanFetchMarketPrice = false;
                continue;
            }

            var resolved = snapshot is not null ? ResolveWebApiData(item, snapshot) : null;
            if (resolved is not null)
            {
                var (data, isExactMatch) = resolved.Value;
                if (isExactMatch && !string.IsNullOrWhiteSpace(data.MarketHashName))
                    item.MarketHashName = data.MarketHashName;

                if (!string.IsNullOrEmpty(data.IconUrl))
                    item.IconUrl = data.IconUrl;
                item.Tradable = data.Tradable;
                item.Marketable = data.Marketable;
                item.CanFetchMarketPrice = !isNonMarketable && (item.CanFetchMarketPrice || data.CanFetchMarketPrice);
                item.IsTemporaryTradeLock = item.IsTemporaryTradeLock || data.IsTemporaryTradeLock;
                enriched++;
            }
            else
            {
                item.Marketable = false;
                item.Tradable = false;
                item.CanFetchMarketPrice = !isNonMarketable && !string.IsNullOrWhiteSpace(item.MarketHashName);
                item.IsTemporaryTradeLock = false;
                defaulted++;
            }
        }

        ShareIconsByDefIndex(items);

        if (enriched > 0 || defaulted > 0)
            _logger.LogInformation("Enriched {Enriched} casket items from cached web API data, {Defaulted} defaulted to price-fetchable by market hash", enriched, defaulted);
    }

    public async Task<int?> GetInventoryCountAsync(ulong steamId64, CancellationToken ct = default)
    {
        try
        {
            if (_webSession is not null)
                await _webSession.EnsureAuthenticatedAsync(ct).ConfigureAwait(false);

            var url = $"https://steamcommunity.com/inventory/{steamId64}/{CS2GameDefinition.CS2AppId}/2?l=english&count=1";
            var json = await BoundedHttpReader.GetStringBoundedAsync(_http, url, MaxWebApiCountBytes, ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("total_inventory_count", out var count)
                && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt32(out var total))
            {
                return total;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch inventory count from Steam web API");
        }

        return null;
    }

    public static void ShareIconsByDefIndex(List<InventoryItem> items)
    {
        var iconByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.IconUrl))
                continue;

            var key = BuildIconShareKey(item);
            if (key is not null)
                iconByKey.TryAdd(key, item.IconUrl);
        }

        foreach (var item in items)
        {
            if (!string.IsNullOrEmpty(item.IconUrl))
                continue;

            var key = BuildIconShareKey(item);
            if (key is not null && iconByKey.TryGetValue(key, out var sharedIcon))
                item.IconUrl = sharedIcon;
        }
    }

    private async Task<(Dictionary<ulong, WebApiItemData> ByAssetId, Dictionary<string, WebApiItemData> ByMarketHashName, Dictionary<string, WebApiItemData> ByBaseName)> FetchWebApiInventoryDataAsync(
        ulong steamId64,
        CancellationToken ct)
    {
        var byAssetId = new Dictionary<ulong, WebApiItemData>();
        var byMarketHashName = new Dictionary<string, WebApiItemData>(StringComparer.OrdinalIgnoreCase);
        var byBaseName = new Dictionary<string, WebApiItemData>(StringComparer.OrdinalIgnoreCase);

        if (_webSession is not null)
            await _webSession.EnsureAuthenticatedAsync(ct).ConfigureAwait(false);

        string? lastAssetId = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var pageCount = 0;

        do
        {
            var url = $"https://steamcommunity.com/inventory/{steamId64}/{CS2GameDefinition.CS2AppId}/2?l=english&count=2000";
            if (lastAssetId is not null)
                url += $"&start_assetid={Uri.EscapeDataString(lastAssetId)}";

            string? json;
            try
            {
                json = await FetchPageWithRetryAsync(url, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (byAssetId.Count > 0)
                {
                    _logger.LogWarning(
                        ex,
                        "Steam Web API pagination stopped on page {Page}; preserving {AssetCount} items from previous pages",
                        pageCount + 1,
                        byAssetId.Count);
                    break;
                }

                throw;
            }

            if (string.IsNullOrWhiteSpace(json))
                break;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object || !ReadJsonFlag(root, "success"))
                break;

            var descMap = new Dictionary<string, WebApiItemData>(StringComparer.Ordinal);
            if (root.TryGetProperty("descriptions", out var descriptions) && descriptions.ValueKind == JsonValueKind.Array)
            {
                ExtractStickerIconsFromDescriptions(descriptions);

                foreach (var desc in descriptions.EnumerateArray())
                {
                    var classid = desc.TryGetProperty("classid", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    var instanceid = desc.TryGetProperty("instanceid", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "0" : "0";
                    string? iconUrl = null;
                    if (desc.TryGetProperty("icon_url_large", out var large) && large.ValueKind == JsonValueKind.String)
                        iconUrl = large.GetString();
                    if (string.IsNullOrEmpty(iconUrl) && desc.TryGetProperty("icon_url", out var small) && small.ValueKind == JsonValueKind.String)
                        iconUrl = small.GetString();

                    var tradable = ReadJsonFlag(desc, "tradable");
                    var marketable = ReadJsonFlag(desc, "marketable");
                    var marketHashName = desc.TryGetProperty("market_hash_name", out var mhn) && mhn.ValueKind == JsonValueKind.String
                        ? mhn.GetString()
                        : null;
                    var hasMarketListing = HasMarketListingCapability(desc);
                    var hasTemporaryAvailability = HasTemporaryMarketAvailabilityHint(desc);
                    var hasTemporaryHint = hasMarketListing || hasTemporaryAvailability;
                    var canFetchMarketPrice = marketable || hasTemporaryHint;
                    var isTemporaryTradeLock = !tradable && !marketable && hasTemporaryHint;

                    if (classid is not null)
                    {
                        var data = new WebApiItemData(iconUrl ?? string.Empty, tradable, marketable, canFetchMarketPrice, isTemporaryTradeLock, marketHashName);
                        descMap[$"{classid}_{instanceid}"] = data;
                        if (!string.IsNullOrEmpty(marketHashName))
                        {
                            if (byMarketHashName.TryGetValue(marketHashName, out var existingByName))
                                byMarketHashName[marketHashName] = MergeWebApiItemData(existingByName, data);
                            else
                                byMarketHashName[marketHashName] = data;

                            var baseName = StripExterior(marketHashName);
                            if (baseName != marketHashName)
                            {
                                if (byBaseName.TryGetValue(baseName, out var existingByBaseName))
                                    byBaseName[baseName] = MergeWebApiItemData(existingByBaseName, data);
                                else
                                    byBaseName[baseName] = data;
                            }
                            else
                            {
                                var genericBase = StripTrailingParenthetical(marketHashName);
                                if (genericBase != marketHashName)
                                    byBaseName.TryAdd(genericBase, data);
                            }
                        }
                    }
                }
            }

            string? fallbackLastAssetId = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var assetIdStr = asset.TryGetProperty("assetid", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                    var classid = asset.TryGetProperty("classid", out var c2) && c2.ValueKind == JsonValueKind.String ? c2.GetString() : null;
                    var instanceid = asset.TryGetProperty("instanceid", out var i2) && i2.ValueKind == JsonValueKind.String ? i2.GetString() ?? "0" : "0";

                    if (assetIdStr is not null && ulong.TryParse(assetIdStr, NumberStyles.None, CultureInfo.InvariantCulture, out var assetId))
                    {
                        fallbackLastAssetId = assetId.ToString(CultureInfo.InvariantCulture);

                        if (classid is not null && descMap.TryGetValue($"{classid}_{instanceid}", out var data))
                            byAssetId[assetId] = data;
                    }
                }
            }

            if (!ReadJsonFlag(root, "more_items"))
                break;

            var topLevelCursor = root.TryGetProperty("last_assetid", out var lastIdProp) && lastIdProp.ValueKind == JsonValueKind.String
                ? lastIdProp.GetString()
                : null;
            var nextCursor = !string.IsNullOrWhiteSpace(topLevelCursor) ? topLevelCursor : fallbackLastAssetId;

            if (string.IsNullOrWhiteSpace(nextCursor) || !seenCursors.Add(nextCursor))
                break;

            lastAssetId = nextCursor;
            pageCount++;
        }
        while (pageCount < MaxPages);

        _logger.LogInformation("Fetched {AssetCount} asset entries and {NameCount} unique descriptions from Steam inventory web API",
            byAssetId.Count, byMarketHashName.Count);
        return (byAssetId, byMarketHashName, byBaseName);
    }

    private Task<string> FetchPageWithRetryAsync(string url, CancellationToken ct)
    {
        return TransientHttpRetry.ExecuteAsync<string>(
            async (_, token) =>
            {
                using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retryAfter = RetryAfterParser.Parse(response);
                    _rateLimiter?.ReportThrottled(retryAfter);
                    throw new HttpRequestException(
                        "Steam inventory Web API rate limited (429).",
                        null,
                        HttpStatusCode.TooManyRequests);
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"Steam inventory Web API returned HTTP {(int)response.StatusCode}.",
                        null,
                        response.StatusCode);
                }

                return await BoundedHttpReader.ReadStringAsync(response.Content, MaxWebApiInventoryPageBytes, token)
                    .ConfigureAwait(false);
            },
            shouldRetry: static ex => ex switch
            {
                // Do not spin-retry 429s after reporting to global rate limiter; preserve partial pages cleanly.
                HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => false,
                _ => TransientHttpRetry.IsTransientException(ex)
            },
            maxAttempts: 3,
            baseDelay: TimeSpan.FromMilliseconds(400),
            maxDelay: TimeSpan.FromSeconds(4),
            delayAsync: _delayAsync,
            ct: ct);
    }

    private static (WebApiItemData Data, bool IsExactMatch)? ResolveWebApiData(
        InventoryItem item,
        WebApiSnapshot snapshot,
        Dictionary<ulong, WebApiItemData>? byAssetId = null)
    {
        if (byAssetId is not null && byAssetId.TryGetValue(item.Id, out var assetData))
            return (assetData, true);

        if (byAssetId is not null && item.OriginalId != item.Id && byAssetId.TryGetValue(item.OriginalId, out var origData))
            return (origData, true);

        if (!string.IsNullOrEmpty(item.MarketHashName))
        {
            if (snapshot.ByMarketHashName.TryGetValue(item.MarketHashName, out var nameData))
                return (nameData, true);

            var baseName = StripExterior(item.MarketHashName);
            if (snapshot.ByBaseName.TryGetValue(baseName, out var baseData))
                return (baseData, false);

            var genericBase = StripTrailingParenthetical(item.MarketHashName);
            if (genericBase != item.MarketHashName && snapshot.ByBaseName.TryGetValue(genericBase, out var genericData))
                return (genericData, false);
        }

        return null;
    }

    internal static bool ReadJsonFlag(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var prop))
            return false;

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => prop.TryGetInt32(out var n) && n == 1,
            JsonValueKind.String => prop.GetString() is { } s
                && (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private static string? BuildIconShareKey(InventoryItem item)
    {
        if (item.DefIndex is 1209 or 1348 or 1349 or 1355 || item.IsGraffiti)
        {
            return !string.IsNullOrWhiteSpace(item.MarketHashName)
                ? $"mhn:{item.MarketHashName}"
                : null;
        }

        if (item.PaintIndex > 0)
            return $"skin:{item.DefIndex}:{item.PaintIndex}";

        return $"def:{item.DefIndex}";
    }

    private static string StripExterior(string marketHashName)
    {
        ReadOnlySpan<string> exteriors =
        [
            " (Factory New)", " (Minimal Wear)", " (Field-Tested)",
            " (Well-Worn)", " (Battle-Scarred)"
        ];
        foreach (var ext in exteriors)
        {
            if (marketHashName.EndsWith(ext, StringComparison.Ordinal))
                return marketHashName[..^ext.Length];
        }
        return marketHashName;
    }

    private static string StripTrailingParenthetical(string value)
    {
        var idx = value.LastIndexOf(" (", StringComparison.Ordinal);
        if (idx > 0 && value.EndsWith(')'))
            return value[..idx];
        return value;
    }

    private static WebApiItemData MergeWebApiItemData(WebApiItemData existing, WebApiItemData candidate)
    {
        var iconUrl = !string.IsNullOrWhiteSpace(existing.IconUrl) ? existing.IconUrl : candidate.IconUrl;
        var mhn = !string.IsNullOrWhiteSpace(existing.MarketHashName) ? existing.MarketHashName : candidate.MarketHashName;
        return new WebApiItemData(
            iconUrl,
            existing.Tradable || candidate.Tradable,
            existing.Marketable || candidate.Marketable,
            existing.CanFetchMarketPrice || candidate.CanFetchMarketPrice,
            existing.IsTemporaryTradeLock || candidate.IsTemporaryTradeLock,
            mhn);
    }

    private static bool HasMarketListingCapability(JsonElement desc)
        => HasMarketListingAction(desc, "market_actions") || HasMarketListingAction(desc, "actions");

    private static bool HasMarketListingAction(JsonElement desc, string propertyName)
    {
        if (!desc.TryGetProperty(propertyName, out var actions) || actions.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var action in actions.EnumerateArray())
        {
            if (!action.TryGetProperty("link", out var link) || link.ValueKind != JsonValueKind.String)
                continue;

            var url = link.GetString();
            if (!string.IsNullOrWhiteSpace(url)
                && url.Contains("/market/listings/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTemporaryMarketAvailabilityHint(JsonElement desc)
    {
        if (HasDescriptionContaining(desc, "owner_descriptions", "trade-protected")
            || HasDescriptionContaining(desc, "descriptions", "trade-protected"))
            return true;

        if (!HasNonZeroMarketRestriction(desc))
            return false;

        return HasAvailabilityText(desc, "owner_descriptions")
            || HasAvailabilityText(desc, "descriptions");
    }

    private static bool HasNonZeroMarketRestriction(JsonElement desc)
    {
        if (!desc.TryGetProperty("market_tradable_restriction", out var restriction))
            return false;

        if (restriction.ValueKind == JsonValueKind.Number)
            return restriction.TryGetInt32(out var value) && value > 0;

        return restriction.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(restriction.GetString());
    }

    private static bool HasAvailabilityText(JsonElement desc, string propertyName)
    {
        if (!desc.TryGetProperty(propertyName, out var descriptions) || descriptions.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var entry in descriptions.EnumerateArray())
        {
            if (!entry.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
                continue;

            var text = value.GetString();
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (text.Contains("Tradable After", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Marketable After", StringComparison.OrdinalIgnoreCase)
                || text.Contains("can be traded after", StringComparison.OrdinalIgnoreCase)
                || text.Contains("can be marketed after", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDescriptionContaining(JsonElement desc, string propertyName, string keyword)
    {
        if (!desc.TryGetProperty(propertyName, out var descriptions) || descriptions.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var entry in descriptions.EnumerateArray())
        {
            if (!entry.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
                continue;

            var text = value.GetString();
            if (!string.IsNullOrWhiteSpace(text)
                && text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    [GeneratedRegex(
        """src="(?<url>https://[^"]+)"\s*title="(?:Souvenir\s+)?(?<type>Sticker|Charm|Patch):\s*(?<name>[^"]+)""",
        RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 200)]
    private static partial Regex StickerImgRegex();

    private void ExtractStickerIconsFromDescriptions(JsonElement descriptions)
    {
        if (_itemDefs is null)
            return;

        var iconCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var desc in descriptions.EnumerateArray())
        {
            if (!desc.TryGetProperty("descriptions", out var innerDescs) || innerDescs.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var inner in innerDescs.EnumerateArray())
            {
                if (!inner.TryGetProperty("value", out var valProp) || valProp.ValueKind != JsonValueKind.String)
                    continue;

                var html = valProp.GetString();
                if (string.IsNullOrEmpty(html)
                    || !(html.Contains("sticker_info", StringComparison.OrdinalIgnoreCase)
                         || html.Contains("keychain_info", StringComparison.OrdinalIgnoreCase)))
                    continue;

                try
                {
                    foreach (Match match in StickerImgRegex().Matches(html))
                    {
                        var iconUrl = match.Groups["url"].Value;
                        var type = match.Groups["type"].Value;
                        var name = match.Groups["name"].Value.Trim();

                        if (string.IsNullOrEmpty(iconUrl)
                            || string.IsNullOrEmpty(name)
                            || !SteamCdnUrl.IsAllowed(iconUrl))
                            continue;

                        iconCache.TryAdd($"{type} | {name}", iconUrl);
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                }
            }
        }

        if (iconCache.Count > 0)
        {
            _itemDefs.PopulateIconCache(iconCache);
            _logger.LogDebug("Extracted {Count} sticker/charm icon URLs from web API descriptions", iconCache.Count);
        }
    }
}
