using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using System.Net;

namespace SIV.Infrastructure.Pricing;

public sealed class PricingService : IPricingService
{
    private readonly IPriceRepository _repo;
    private readonly IPriceProvider _priceProvider;
    private readonly IAuthService _auth;
    private readonly ISettingsService _settings;
    private readonly ILogger<PricingService> _logger;
    private readonly SemaphoreSlim _dbWriteLock = new(1, 1);

    private PriceFetchSession? _currentSession;
    private uint _currentAppId;

    public event Action<PriceFetchProgress>? OnProgressChanged;
    public event Action<PriceResult>? OnPriceFetched;

    public PricingService(
        IPriceRepository repo,
        IPriceProvider priceProvider,
        IAuthService auth,
        ISettingsService settings,
        ILogger<PricingService> logger)
    {
        _repo = repo;
        _priceProvider = priceProvider;
        _auth = auth;
        _settings = settings;
        _logger = logger;
    }

    public async Task StartPriceFetchAsync(uint appId, IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        _currentAppId = appId;
        _logger.LogInformation("Starting price fetch for {Count} items, AppId={AppId}", marketHashNames.Count, appId);
        var cacheDuration = TimeSpan.FromHours(_settings.PriceCacheDurationHours);

        var session = await _repo.GetActiveSessionAsync(ct);

        if (session is not null)
        {
            var staleQueue = await _repo.GetPendingQueueItemsAsync(session.Id, int.MaxValue, ct);
            var staleNames = new HashSet<string>(staleQueue.Select(q => q.MarketHashName));
            var newNames = new HashSet<string>(marketHashNames);

            if (staleNames.SetEquals(newNames))
            {
                _currentSession = session;
                session.Status = SessionStatus.InProgress;
                session.LastUpdatedAt = DateTime.UtcNow;
                await _repo.UpdateSessionAsync(session, ct);
            }
            else
            {
                session.Status = SessionStatus.Completed;
                session.LastUpdatedAt = DateTime.UtcNow;
                await _repo.UpdateSessionAsync(session, ct);
                session = null;
            }
        }

        if (session is null)
        {
            session = new PriceFetchSession
            {
                GameAppId = (int)appId,
                SteamId = _auth.CurrentSteamId ?? string.Empty,
                TotalItems = marketHashNames.Count,
                FetchedItems = 0,
                Status = SessionStatus.InProgress,
                StartedAt = DateTime.UtcNow,
                LastUpdatedAt = DateTime.UtcNow
            };
            session = await _repo.CreateSessionAsync(session, ct);
            _currentSession = session;

            var queueItems = new List<PriceFetchQueueItem>();
            var cachedPrices = await _repo.GetPricesByNamesAsync(marketHashNames, ct);
            var cachedByName = cachedPrices.ToDictionary(p => p.MarketHashName, StringComparer.OrdinalIgnoreCase);
            foreach (var name in marketHashNames)
            {
                var isFresh = cachedByName.TryGetValue(name, out var cached)
                    && (DateTime.UtcNow - cached.UpdatedAt) < cacheDuration;

                queueItems.Add(new PriceFetchQueueItem
                {
                    SessionId = session.Id,
                    MarketHashName = name,
                    Status = isFresh ? FetchItemStatus.Fetched : FetchItemStatus.Pending
                });
            }
            await _repo.AddQueueItemsAsync(queueItems, ct);

            session.FetchedItems = queueItems.Count(q => q.Status == FetchItemStatus.Fetched);
            await _repo.UpdateSessionAsync(session, ct);
        }

        await ProcessQueueAsync(session, ct);
    }

    private async Task ProcessQueueAsync(PriceFetchSession session, CancellationToken ct)
    {
        var maxRetries = Math.Max(1, _settings.PriceMaxConsecutiveFailures);
        var concurrency = Math.Clamp(_settings.PriceMaxConcurrency, 1, 16);
        var limiter = new AdaptiveRateLimiter(
            initialDelayMs: Math.Clamp(_settings.PriceRequestDelayMs, 200, 2000),
            minDelayMs: 200,
            maxDelayMs: 8000);

        // Run the whole fetch off the UI thread; only progress notifications cross back.
        await Task.Run(async () =>
        {
            var fetched = await _repo.GetQueueCountByStatusAsync(session.Id, FetchItemStatus.Fetched, ct);
            var failedLive = 0;

            const int maxPasses = 5;
            for (var pass = 0; pass < maxPasses && !ct.IsCancellationRequested; pass++)
            {
                var pending = await _repo.GetPendingQueueItemsAsync(session.Id, int.MaxValue, ct);
                if (pending.Count == 0)
                    break;

                var successes = 0;
                var throttles = 0;

                await Parallel.ForEachAsync(
                    pending,
                    new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
                    async (item, token) =>
                    {
                        try
                        {
                            await limiter.WaitAsync(token);

                            var results = await _priceProvider.GetPricesAsync([item.MarketHashName], token);
                            var result = results.FirstOrDefault();

                            if (result?.PriceUSD is { } price)
                            {
                                await SavePriceAsync(item.MarketHashName, price, result.Source, token);
                                item.Status = FetchItemStatus.Fetched;
                                item.LastError = null;
                                limiter.ReportSuccess();
                                Interlocked.Increment(ref successes);
                                OnPriceFetched?.Invoke(result with { UpdatedAt = DateTime.UtcNow });
                                ReportProgress(session, Interlocked.Increment(ref fetched), Volatile.Read(ref failedLive));
                            }
                            else
                            {
                                item.RetryCount++;
                                item.LastError = "No price returned";
                                item.Status = item.RetryCount >= maxRetries ? FetchItemStatus.Failed : FetchItemStatus.Pending;
                                if (item.Status == FetchItemStatus.Failed)
                                    Interlocked.Increment(ref failedLive);
                                limiter.ReportError();
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            // Always retry rate-limited items; the limiter slows the whole batch down.
                            item.RetryCount++;
                            item.LastError = "Rate limited";
                            item.Status = FetchItemStatus.Pending;
                            limiter.ReportThrottled();
                            Interlocked.Increment(ref throttles);
                        }
                        catch (Exception ex)
                        {
                            item.RetryCount++;
                            item.LastError = ex.Message;
                            item.Status = item.RetryCount >= maxRetries ? FetchItemStatus.Failed : FetchItemStatus.Pending;
                            if (item.Status == FetchItemStatus.Failed)
                                Interlocked.Increment(ref failedLive);
                            limiter.ReportError();
                            _logger.LogDebug(ex, "Error fetching price for {Name}", item.MarketHashName);
                        }

                        await UpdateQueueItemSafeAsync(item, token);
                    });

                await PersistSessionProgressAsync(session, fetched, ct);

                // Nothing succeeded and nothing was merely rate-limited — another pass won't help.
                if (successes == 0 && throttles == 0)
                    break;

                if (throttles > 0)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_settings.PriceRetryDelaySeconds, 1, 30)), ct);
            }
        }, ct);

        var failedCount = await _repo.GetQueueCountByStatusAsync(session.Id, FetchItemStatus.Failed, ct);
        var fetchedCount = await _repo.GetQueueCountByStatusAsync(session.Id, FetchItemStatus.Fetched, ct);
        session.FetchedItems = fetchedCount;
        session.Status = SessionStatus.Completed;
        session.LastUpdatedAt = DateTime.UtcNow;
        await UpdateSessionSafeAsync(session, ct);
        NotifyProgress(session, failedCount > 0 ? $"{failedCount} item(s) couldn't be priced" : null, failedCount);
    }

    private void ReportProgress(PriceFetchSession session, int fetched, int failed)
    {
        session.FetchedItems = fetched;
        NotifyProgress(session, failed: failed);
    }

    private async Task SavePriceAsync(string marketHashName, decimal price, string? source, CancellationToken ct)
    {
        await _dbWriteLock.WaitAsync(ct);
        try
        {
            await _repo.UpsertPriceAsync(new Price
            {
                MarketHashName = marketHashName,
                PriceUSD = price,
                Source = source ?? _priceProvider.SourceName,
                RequestUrl = BuildRequestUrl(_currentAppId, marketHashName),
                UpdatedAt = DateTime.UtcNow
            }, ct);
        }
        finally
        {
            _dbWriteLock.Release();
        }
    }

    private async Task UpdateQueueItemSafeAsync(PriceFetchQueueItem item, CancellationToken ct)
    {
        await _dbWriteLock.WaitAsync(ct);
        try
        {
            await _repo.UpdateQueueItemAsync(item, ct);
        }
        finally
        {
            _dbWriteLock.Release();
        }
    }

    private async Task UpdateSessionSafeAsync(PriceFetchSession session, CancellationToken ct)
    {
        await _dbWriteLock.WaitAsync(ct);
        try
        {
            await _repo.UpdateSessionAsync(session, ct);
        }
        finally
        {
            _dbWriteLock.Release();
        }
    }

    private async Task PersistSessionProgressAsync(PriceFetchSession session, int fetched, CancellationToken ct)
    {
        session.FetchedItems = fetched;
        session.LastUpdatedAt = DateTime.UtcNow;
        await UpdateSessionSafeAsync(session, ct);
    }

    public async Task<PriceFetchProgress> GetProgressAsync(CancellationToken ct = default)
    {
        var session = _currentSession ?? await _repo.GetActiveSessionAsync(ct);
        if (session is null)
            return new PriceFetchProgress(0, 0, 0, SessionStatus.Completed, null);

        var failed = await _repo.GetQueueCountByStatusAsync(session.Id, FetchItemStatus.Failed, ct);
        return new PriceFetchProgress(session.TotalItems, session.FetchedItems, failed, session.Status, null);
    }

    public async Task<PriceSummaryDto> GetSummaryAsync(IReadOnlyList<InventoryGroupDto> groups, CancellationToken ct = default)
    {
        var resultGroups = new List<InventoryGroupDto>();
        decimal totalValue = 0;
        int withPrice = 0, withoutPrice = 0;
        DateTime? oldestDate = null;
        int totalItems = 0;

        foreach (var group in groups)
        {
            var price = await _repo.GetPriceAsync(group.MarketHashName, ct);
            decimal? pricePerItem = price?.PriceUSD;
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

    public async Task<PriceResult?> FetchSinglePriceAsync(string marketHashName, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            var cacheDuration = TimeSpan.FromHours(_settings.PriceCacheDurationHours);
            var cached = await _repo.GetPriceAsync(marketHashName, ct);
            if (cached is not null && (DateTime.UtcNow - cached.UpdatedAt) < cacheDuration)
                return new PriceResult(cached.MarketHashName, cached.PriceUSD, cached.Source, cached.UpdatedAt, FromCache: true);
        }

        try
        {
            var results = await _priceProvider.GetPricesAsync([marketHashName], ct);
            var result = results.FirstOrDefault();

            if (result is not null && result.PriceUSD.HasValue)
            {
                var now = DateTime.UtcNow;
                await SavePriceAsync(marketHashName, result.PriceUSD.Value, result.Source, ct);
                return result with { UpdatedAt = now };
            }
            return result;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch single price for {Name}", marketHashName);
            return null;
        }
    }

    public async Task<IReadOnlyList<PriceResult>> LoadCachedPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        var cacheDuration = TimeSpan.FromHours(_settings.PriceCacheDurationHours);
        var prices = await _repo.GetPricesByNamesAsync(marketHashNames, ct);

        return prices
            .Where(p => (DateTime.UtcNow - p.UpdatedAt) < cacheDuration)
            .Select(p => new PriceResult(p.MarketHashName, p.PriceUSD, p.Source, p.UpdatedAt, FromCache: true))
            .ToList();
    }

    private static string BuildRequestUrl(uint appId, string marketHashName)
    {
        var encoded = Uri.EscapeDataString(marketHashName);
        return $"https://steamcommunity.com/market/listings/{appId}/{encoded}/render/?start=0&count=10&currency=1";
    }

    private void NotifyProgress(PriceFetchSession session, string? message = null, int failed = 0)
    {
        OnProgressChanged?.Invoke(new PriceFetchProgress(
            session.TotalItems, session.FetchedItems, failed, session.Status, message));
    }
}
