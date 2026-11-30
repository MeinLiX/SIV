using SIV.Application.DTOs;

namespace SIV.Application.Interfaces;

public interface IPricingService
{
    RateLimitStatus CurrentRateLimitStatus { get; }

    Task StartPriceFetchAsync(uint appId, IReadOnlyList<string> marketHashNames, CancellationToken ct = default);
    Task<PriceResult?> FetchSinglePriceAsync(string marketHashName, bool forceRefresh = false, CancellationToken ct = default);
    Task<PriceFetchProgress> GetProgressAsync(CancellationToken ct = default);
    Task<PriceSummaryDto> GetSummaryAsync(IReadOnlyList<InventoryGroupDto> groups, CancellationToken ct = default);
    Task<IReadOnlyList<PriceResult>> LoadCachedPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(
        IEnumerable<string> marketHashNames,
        int appId = 730,
        bool includeStale = true,
        CancellationToken ct = default);

    void UpdateScope(
        string scopeId,
        IReadOnlyCollection<string> marketHashNames,
        MarketPricePriority priority,
        int appId = 730);

    void CancelScope(string scopeId);

    Task<PriceResult?> RequestPriorityPriceAsync(
        string marketHashName,
        MarketPricePriority priority,
        int appId = 730,
        bool forceRefresh = false,
        CancellationToken ct = default);

    Task<int> EnsureBulkPricesLoadedAsync(
        int appId = 730,
        IEnumerable<string>? targetMarketHashNames = null,
        CancellationToken ct = default);

    event Action<PriceFetchProgress>? OnProgressChanged;
    event Action<PriceResult>? OnPriceFetched;
    event Action<RateLimitStatus>? OnRateLimitStateChanged;
}
