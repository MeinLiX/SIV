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
    private readonly ICacheManagementService? _cacheManagement;
    private readonly ILogger<PricingService> _logger;
    private readonly MarketPriceScheduler _scheduler;
    private readonly SemaphoreSlim _manualFetchLock = new(1, 1);
    private readonly object _progressLock = new();

    private uint _currentAppId = CsgoTraderPriceFeed.Cs2AppId;
    private volatile PriceFetchProgress _lastProgress = new(0, 0, 0, SessionStatus.Completed, null);
    private int _disposed;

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
        CsgoTraderPriceFeed? bulkFeed = null,
        ICacheManagementService? cacheManagement = null)
    {
        _repo = repo;
        _rateLimiter = rateLimiter;
        _settings = settings;
        _cacheManagement = cacheManagement;
        _logger = logger;

        _scheduler = new MarketPriceScheduler(repo, priceProvider, settings, logger, bulkFeed);
        _scheduler.OnPriceResolved += HandlePriceResolved;
        _rateLimiter.OnRateLimitStateChanged += HandleRateLimitStateChanged;
        if (_cacheManagement is not null)
            _cacheManagement.CacheCleared += HandleCacheCleared;
    }

    internal void ClearCache() => _scheduler.ClearCache();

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
        await _manualFetchLock.WaitAsync(ct).ConfigureAwait(false);
        try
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
                // Bounded pump prevents spawning hundreds of simultaneous TCS/CancellationTokenRegistrations
                // while keeping Visible/Immediate viewport and hover requests prioritized in the shared scheduler.
                var pumpCount = Math.Min(pending.Count, Math.Clamp(_settings.PriceMaxConcurrency * 2, 2, 8));
                var nextIndex = -1;
                var pumps = new Task[pumpCount];

                for (var p = 0; p < pumpCount; p++)
                {
                    pumps[p] = Task.Run(async () =>
                    {
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            var idx = Interlocked.Increment(ref nextIndex);
                            if (idx >= pending.Count)
                                break;

                            var result = await _scheduler.RequestPriorityPriceCoreAsync(
                                pending[idx],
                                MarketPricePriority.Background,
                                (int)appId,
                                forceRefresh: true,
                                skipCacheCheck: true,
                                ct).ConfigureAwait(false);

                            lock (_progressLock)
                            {
                                if (result?.PriceUSD is not null)
                                    fetched++;
                                else
                                    failed++;

                                var progress = new PriceFetchProgress(
                                    total,
                                    fetched,
                                    failed,
                                    SessionStatus.InProgress,
                                    null);
                                _lastProgress = progress;
                                EmitProgress(progress);
                            }
                        }
                    }, ct);
                }

                await Task.WhenAll(pumps).ConfigureAwait(false);

                lock (_progressLock)
                {
                    var completed = new PriceFetchProgress(
                        total,
                        fetched,
                        failed,
                        SessionStatus.Completed,
                        failed > 0 ? $"{failed} item(s) couldn't be priced" : null);
                    _lastProgress = completed;
                    EmitProgress(completed);
                }
            }
            catch (OperationCanceledException)
            {
                lock (_progressLock)
                {
                    var cancelled = new PriceFetchProgress(
                        total,
                        fetched,
                        failed,
                        SessionStatus.Paused,
                        "Price fetch cancelled");
                    _lastProgress = cancelled;
                    EmitProgress(cancelled);
                }

                throw;
            }
        }
        finally
        {
            _manualFetchLock.Release();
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

    private void HandleCacheCleared(CacheScope scope)
    {
        if (scope is CacheScope.Prices or CacheScope.All)
            _scheduler.ClearCache();
    }

    private void HandlePriceResolved(PriceResult result)
        => OnPriceFetched?.Invoke(result);

    private void HandleRateLimitStateChanged(RateLimitStatus status)
        => OnRateLimitStateChanged?.Invoke(status);

    private void UpdateProgress(PriceFetchProgress progress)
    {
        lock (_progressLock)
        {
            _lastProgress = progress;
            EmitProgress(progress);
        }
    }

    private void EmitProgress(PriceFetchProgress progress)
    {
        var handlers = OnProgressChanged;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<PriceFetchProgress>)handler)(progress);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "OnProgressChanged subscriber threw");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _scheduler.OnPriceResolved -= HandlePriceResolved;
        _rateLimiter.OnRateLimitStateChanged -= HandleRateLimitStateChanged;
        if (_cacheManagement is not null)
            _cacheManagement.CacheCleared -= HandleCacheCleared;

        _scheduler.Dispose();
        _manualFetchLock.Dispose();
    }
}
