using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;

namespace SIV.Infrastructure.Pricing;

public sealed class PricingService : IPricingService, IDisposable
{
    private readonly IPriceRepository _repo;
    private readonly ISteamMarketRateLimiter _rateLimiter;
    private readonly ISettingsService _settings;
    private readonly ILogger<PricingService> _logger;
    private readonly MarketPriceScheduler _scheduler;

    private uint _currentAppId = CsgoTraderPriceFeed.Cs2AppId;
    private PriceFetchProgress _lastProgress = new(0, 0, 0, SessionStatus.Completed, null);

    public event Action<PriceFetchProgress>? OnProgressChanged;
    public event Action<PriceResult>? OnPriceFetched;
    public event Action<RateLimitStatus>? OnRateLimitStateChanged;

    public RateLimitStatus CurrentRateLimitStatus => _rateLimiter.CurrentStatus;

    public PricingService(
        IPriceRepository repo,
        IPriceProvider priceProvider,
        ISteamMarketRateLimiter rateLimiter,
        ISettingsService settings,
        ILogger<PricingService> logger,
        CsgoTraderPriceFeed? bulkFeed = null)
    {
        _repo = repo;
        _rateLimiter = rateLimiter;
        _settings = settings;
        _logger = logger;

        _scheduler = new MarketPriceScheduler(repo, priceProvider, settings, logger, bulkFeed);
        _scheduler.OnPriceResolved += HandlePriceResolved;
        _rateLimiter.OnRateLimitStateChanged += HandleRateLimitStateChanged;
    }

    public Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(
        IEnumerable<string> marketHashNames,
        int appId = CsgoTraderPriceFeed.Cs2AppId,
        bool includeStale = true,
        CancellationToken ct = default)
        => _scheduler.GetCachedPricesAsync(marketHashNames, appId, includeStale, ct);

    public void UpdateScope(
        string scopeId,
        IReadOnlyCollection<string> marketHashNames,
        MarketPricePriority priority,
        int appId = CsgoTraderPriceFeed.Cs2AppId)
    {
        _currentAppId = (uint)appId;
        _scheduler.UpdateScope(scopeId, marketHashNames, priority, appId);
    }

    public void CancelScope(string scopeId) => _scheduler.CancelScope(scopeId);

    public Task<PriceResult?> RequestPriorityPriceAsync(
        string marketHashName,
        MarketPricePriority priority,
        int appId = CsgoTraderPriceFeed.Cs2AppId,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        _currentAppId = (uint)appId;
        return _scheduler.RequestPriorityPriceAsync(marketHashName, priority, appId, forceRefresh, ct);
    }

    public Task<int> EnsureBulkPricesLoadedAsync(
        int appId = CsgoTraderPriceFeed.Cs2AppId,
        IEnumerable<string>? targetMarketHashNames = null,
        CancellationToken ct = default)
        => _scheduler.EnsureBulkPricesLoadedAsync(appId, targetMarketHashNames, ct);

    public async Task StartPriceFetchAsync(uint appId, IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        _currentAppId = appId;
        var distinct = marketHashNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _logger.LogInformation("Starting background price fetch for {Count} items, AppId={AppId}", distinct.Count, appId);

        if (distinct.Count == 0)
        {
            UpdateProgress(new PriceFetchProgress(0, 0, 0, SessionStatus.Completed, null));
            return;
        }

        // Fast bulk bootstrap first when enabled for CS2.
        if (appId == CsgoTraderPriceFeed.Cs2AppId && _settings.UseBulkPriceFeed)
            await _scheduler.EnsureBulkPricesLoadedAsync((int)appId, distinct, ct).ConfigureAwait(false);

        // Determine which items still need a live Steam Market price.
        // Bulk-feed prices ("csgotrader_steam") are great for instant bootstrap,
        // but an explicit "Fetch Prices" click should refresh them against live Steam Market.
        var freshMap = await _scheduler.GetCachedPricesAsync(distinct, (int)appId, includeStale: false, ct)
            .ConfigureAwait(false);

        var liveFreshNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fetched = 0;
        var failed = 0;
        foreach (var (name, result) in freshMap)
        {
            if (string.Equals(result.Source, CsgoTraderPriceFeed.SourceName, StringComparison.OrdinalIgnoreCase))
                continue;

            liveFreshNames.Add(name);
            if (result.PriceUSD.HasValue)
                fetched++;
            else if (result.IsUnavailable)
                failed++;
        }

        var total = distinct.Count;
        var pending = distinct.Where(n => !liveFreshNames.Contains(n)).ToList();

        // If every item already has a fresh live price, honor the user's explicit click by refreshing all of them.
        if (pending.Count == 0)
        {
            fetched = 0;
            failed = 0;
            pending = distinct;
        }

        UpdateProgress(new PriceFetchProgress(total, fetched, failed, SessionStatus.InProgress, null));

        try
        {
            // Schedule all pending items at Background priority through the unified deduplicating scheduler
            // so Visible/Immediate viewport and hover requests always take precedence.
            var tasks = pending.Select(async name =>
            {
                var result = await _scheduler.RequestPriorityPriceCoreAsync(
                    name,
                    MarketPricePriority.Background,
                    (int)appId,
                    forceRefresh: true,
                    skipCacheCheck: true,
                    ct).ConfigureAwait(false);

                if (result?.PriceUSD is not null)
                    Interlocked.Increment(ref fetched);
                else
                    Interlocked.Increment(ref failed);

                UpdateProgress(new PriceFetchProgress(
                    total,
                    Volatile.Read(ref fetched),
                    Volatile.Read(ref failed),
                    SessionStatus.InProgress,
                    null));
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);

            var finalFailed = Volatile.Read(ref failed);
            var finalFetched = Volatile.Read(ref fetched);
            UpdateProgress(new PriceFetchProgress(
                total,
                finalFetched,
                finalFailed,
                SessionStatus.Completed,
                finalFailed > 0 ? $"{finalFailed} item(s) couldn't be priced" : null));
        }
        catch (OperationCanceledException)
        {
            UpdateProgress(new PriceFetchProgress(
                total,
                Volatile.Read(ref fetched),
                Volatile.Read(ref failed),
                SessionStatus.Paused,
                "Price fetch cancelled"));
            throw;
        }
    }

    public Task<PriceFetchProgress> GetProgressAsync(CancellationToken ct = default)
        => Task.FromResult(_lastProgress);

    public async Task<PriceSummaryDto> GetSummaryAsync(IReadOnlyList<InventoryGroupDto> groups, CancellationToken ct = default)
    {
        if (groups.Count == 0)
            return new PriceSummaryDto(0m, 0, 0, 0, null, []);

        // Single batched lookup instead of N+1 DB queries per group.
        var names = groups
            .Select(g => g.MarketHashName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var prices = await _repo.GetPricesByNamesAsync(names, ct).ConfigureAwait(false);
        var priceMap = new Dictionary<string, Domain.Entities.Price>(prices.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var row in prices)
            priceMap[row.MarketHashName] = row;

        var resultGroups = new List<InventoryGroupDto>(groups.Count);
        decimal totalValue = 0;
        int withPrice = 0, withoutPrice = 0;
        DateTime? oldestDate = null;
        int totalItems = 0;

        foreach (var group in groups)
        {
            priceMap.TryGetValue(group.MarketHashName, out var price);
            decimal? pricePerItem = price is { IsUnavailable: false, PriceUSD: > 0 } ? price.PriceUSD : null;
            decimal? groupTotal = pricePerItem.HasValue ? pricePerItem.Value * group.Count : null;

            resultGroups.Add(group with { PricePerItem = pricePerItem, TotalPrice = groupTotal });

            if (pricePerItem.HasValue)
            {
                totalValue += groupTotal!.Value;
                withPrice += group.Count;
                if (price!.UpdatedAt < (oldestDate ?? DateTime.MaxValue))
                    oldestDate = price.UpdatedAt;
            }
            else
            {
                withoutPrice += group.Count;
            }
            totalItems += group.Count;
        }

        return new PriceSummaryDto(totalValue, totalItems, withPrice, withoutPrice, oldestDate, resultGroups);
    }

    public Task<PriceResult?> FetchSinglePriceAsync(string marketHashName, bool forceRefresh = false, CancellationToken ct = default)
        => _scheduler.RequestPriorityPriceAsync(
            marketHashName,
            MarketPricePriority.Immediate,
            (int)_currentAppId,
            forceRefresh,
            ct);

    public async Task<IReadOnlyList<PriceResult>> LoadCachedPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        var map = await _scheduler.GetCachedPricesAsync(marketHashNames, (int)_currentAppId, includeStale: true, ct)
            .ConfigureAwait(false);
        return map.Values.Where(r => !r.IsUnavailable && r.PriceUSD.HasValue).ToList();
    }

    private void HandlePriceResolved(PriceResult result)
        => OnPriceFetched?.Invoke(result);

    private void HandleRateLimitStateChanged(RateLimitStatus status)
        => OnRateLimitStateChanged?.Invoke(status);

    private void UpdateProgress(PriceFetchProgress progress)
    {
        _lastProgress = progress;
        OnProgressChanged?.Invoke(progress);
    }

    public void Dispose()
    {
        _scheduler.OnPriceResolved -= HandlePriceResolved;
        _rateLimiter.OnRateLimitStateChanged -= HandleRateLimitStateChanged;
        _scheduler.Dispose();
    }
}
