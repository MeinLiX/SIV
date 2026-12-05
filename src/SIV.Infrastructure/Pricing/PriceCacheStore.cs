using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using System.Collections.Concurrent;

namespace SIV.Infrastructure.Pricing;

/// <summary>
/// Bounded L1 memory cache + L2 SQLite + CSGOTrader bulk price store implementing
/// stale-while-revalidate (SWR) and negative-cache TTL policies.
/// </summary>
internal sealed class PriceCacheStore
{
    internal const int DefaultMaxL1Entries = 25_000;
    private static readonly TimeSpan StaleTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromHours(12);

    internal sealed record CachedEntry(
        string MarketHashName,
        decimal? PriceUsd,
        string Source,
        DateTime UpdatedAtUtc,
        bool IsUnavailable,
        long LastAccessTicks);

    private readonly IPriceRepository _repo;
    private readonly ISettingsService _settings;
    private readonly CsgoTraderPriceFeed? _bulkFeed;
    private readonly PriceWriteBuffer _writeBuffer;
    private readonly Func<DateTime> _utcNow;
    private readonly int _maxL1Entries;
    private readonly ConcurrentDictionary<string, CachedEntry> _l1Cache = new(StringComparer.OrdinalIgnoreCase);
    private int _pruningL1;

    public PriceCacheStore(
        IPriceRepository repo,
        ISettingsService settings,
        CsgoTraderPriceFeed? bulkFeed,
        PriceWriteBuffer writeBuffer,
        Func<DateTime> utcNow,
        int maxL1Entries = DefaultMaxL1Entries)
    {
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _bulkFeed = bulkFeed;
        _writeBuffer = writeBuffer ?? throw new ArgumentNullException(nameof(writeBuffer));
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        _maxL1Entries = Math.Max(64, maxL1Entries);
    }

    public int L1Count => _l1Cache.Count;

    private TimeSpan FreshTtl => TimeSpan.FromHours(Math.Max(1, _settings.PriceCacheDurationHours));

    public bool IsFreshInL1(string marketHashName, DateTime now)
    {
        if (!_l1Cache.TryGetValue(marketHashName, out var entry))
            return false;

        return IsFreshEntry(entry, now);
    }

    public void Clear()
    {
        _l1Cache.Clear();
        _writeBuffer.DiscardPending();
    }

    public void StoreLivePrice(string name, decimal priceUsd, string source, uint appId, DateTime now)
    {
        PutL1(new CachedEntry(name, priceUsd, source, now, IsUnavailable: false, now.Ticks));
        _writeBuffer.Enqueue(name, priceUsd, source, appId, now, isUnavailable: false);
    }

    public void StoreUnavailable(string name, string source, uint appId, DateTime now)
    {
        PutL1(new CachedEntry(name, null, source, now, IsUnavailable: true, now.Ticks));
        _writeBuffer.Enqueue(name, 0m, source, appId, now, isUnavailable: true);
    }

    public async Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(
        IEnumerable<string> marketHashNames,
        int appId,
        bool includeStale,
        CancellationToken ct = default)
    {
        var distinct = marketHashNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = new Dictionary<string, PriceResult>(StringComparer.OrdinalIgnoreCase);
        if (distinct.Count == 0)
            return results;

        var now = _utcNow();
        var missingFromL1 = new List<string>();

        foreach (var name in distinct)
        {
            if (_l1Cache.TryGetValue(name, out var entry))
            {
                if (TryBuildCachedResult(entry, now, includeStale, out var res))
                {
                    results[name] = res;
                    _l1Cache[name] = entry with { LastAccessTicks = now.Ticks };
                }
            }
            else
            {
                missingFromL1.Add(name);
            }
        }

        if (missingFromL1.Count > 0)
        {
            var dbRows = await _repo.GetPricesByNamesAsync(missingFromL1, ct).ConfigureAwait(false);
            foreach (var row in dbRows)
            {
                var entry = new CachedEntry(
                    row.MarketHashName,
                    row.IsUnavailable ? null : row.PriceUSD,
                    row.Source,
                    DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc),
                    row.IsUnavailable,
                    now.Ticks);

                PutL1(entry);
                if (TryBuildCachedResult(entry, now, includeStale, out var res))
                    results[row.MarketHashName] = res;
            }

            // Fill remaining misses from CSGOTrader bulk feed if loaded & enabled for CS2.
            if (appId == CsgoTraderPriceFeed.Cs2AppId && _settings.UseBulkPriceFeed && _bulkFeed is { IsLoaded: true })
            {
                foreach (var name in missingFromL1)
                {
                    if (results.ContainsKey(name))
                        continue;

                    if (_bulkFeed.TryGetPrice(name, out var bulkPrice, out var updatedAt))
                    {
                        var entry = new CachedEntry(name, bulkPrice, CsgoTraderPriceFeed.SourceName, updatedAt, false, now.Ticks);
                        if (_l1Cache.TryAdd(name, entry))
                            MaybePruneL1();
                        _writeBuffer.Enqueue(name, bulkPrice, CsgoTraderPriceFeed.SourceName, (uint)appId, updatedAt, false);
                        results[name] = new PriceResult(name, bulkPrice, CsgoTraderPriceFeed.SourceName, updatedAt, FromCache: true);
                    }
                }
            }
        }

        return results;
    }

    public async Task<int> EnsureBulkPricesLoadedAsync(
        int appId,
        IEnumerable<string>? targetMarketHashNames,
        string liveSourceName,
        Action<PriceResult> onResolved,
        CancellationToken ct = default)
    {
        if (appId != CsgoTraderPriceFeed.Cs2AppId || !_settings.UseBulkPriceFeed || _bulkFeed is null)
            return 0;

        var loaded = await _bulkFeed.EnsureLoadedAsync(ct).ConfigureAwait(false);
        if (!loaded)
            return 0;

        if (targetMarketHashNames is null)
            return _bulkFeed.ItemCount;

        var targets = targetMarketHashNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (targets.Count == 0)
            return 0;

        // Fetch existing DB entries in one chunked query so we never overwrite fresher live steam_market prices.
        var existingDb = await _repo.GetPricesByNamesAsync(targets, ct).ConfigureAwait(false);
        var existingMap = new Dictionary<string, Price>(existingDb.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var row in existingDb)
            existingMap[row.MarketHashName] = row;

        var now = _utcNow();
        var freshTtl = FreshTtl;
        var applied = 0;

        foreach (var name in targets)
        {
            ct.ThrowIfCancellationRequested();

            if (!_bulkFeed.TryGetPrice(name, out var bulkPrice, out var bulkUpdatedAt))
                continue;

            // Skip if L1 or L2 already has a fresh live steam_market price.
            if (_l1Cache.TryGetValue(name, out var l1)
                && !l1.IsUnavailable
                && string.Equals(l1.Source, liveSourceName, StringComparison.OrdinalIgnoreCase)
                && (now - l1.UpdatedAtUtc) < freshTtl)
            {
                continue;
            }

            if (existingMap.TryGetValue(name, out var dbRow)
                && !dbRow.IsUnavailable
                && string.Equals(dbRow.Source, liveSourceName, StringComparison.OrdinalIgnoreCase)
                && (now - DateTime.SpecifyKind(dbRow.UpdatedAt, DateTimeKind.Utc)) < freshTtl)
            {
                continue;
            }

            PutL1(new CachedEntry(name, bulkPrice, CsgoTraderPriceFeed.SourceName, bulkUpdatedAt, false, now.Ticks));
            _writeBuffer.Enqueue(name, bulkPrice, CsgoTraderPriceFeed.SourceName, (uint)appId, bulkUpdatedAt, false);
            applied++;

            onResolved(new PriceResult(name, bulkPrice, CsgoTraderPriceFeed.SourceName, bulkUpdatedAt, FromCache: true));
        }

        return applied;
    }

    private void PutL1(CachedEntry entry)
    {
        _l1Cache[entry.MarketHashName] = entry;
        if (_l1Cache.Count > _maxL1Entries)
            MaybePruneL1();
    }

    private void MaybePruneL1()
    {
        if (_l1Cache.Count <= _maxL1Entries)
            return;

        if (Interlocked.CompareExchange(ref _pruningL1, 1, 0) != 0)
            return;

        try
        {
            var snapshot = _l1Cache.ToArray();
            if (snapshot.Length <= _maxL1Entries)
                return;

            var targetSize = (int)(_maxL1Entries * 0.8);
            var removeCount = snapshot.Length - targetSize;
            Array.Sort(snapshot, static (a, b) => a.Value.LastAccessTicks.CompareTo(b.Value.LastAccessTicks));

            for (var i = 0; i < removeCount; i++)
                _l1Cache.TryRemove(snapshot[i].Key, out _);
        }
        finally
        {
            Interlocked.Exchange(ref _pruningL1, 0);
        }
    }

    private bool TryBuildCachedResult(CachedEntry entry, DateTime now, bool includeStale, out PriceResult result)
    {
        var age = now - entry.UpdatedAtUtc;

        if (entry.IsUnavailable)
        {
            if (age < NegativeTtl)
            {
                result = new PriceResult(
                    entry.MarketHashName,
                    null,
                    entry.Source,
                    entry.UpdatedAtUtc,
                    FromCache: true,
                    IsUnavailable: true,
                    IsStale: false);
                return true;
            }

            result = default!;
            return false;
        }

        if (age < FreshTtl)
        {
            result = new PriceResult(
                entry.MarketHashName,
                entry.PriceUsd,
                entry.Source,
                entry.UpdatedAtUtc,
                FromCache: true,
                IsUnavailable: false,
                IsStale: false);
            return true;
        }

        if (includeStale && age < StaleTtl)
        {
            result = new PriceResult(
                entry.MarketHashName,
                entry.PriceUsd,
                entry.Source,
                entry.UpdatedAtUtc,
                FromCache: true,
                IsUnavailable: false,
                IsStale: true);
            return true;
        }

        result = default!;
        return false;
    }

    private bool IsFreshEntry(CachedEntry entry, DateTime now)
    {
        var age = now - entry.UpdatedAtUtc;
        return entry.IsUnavailable ? age < NegativeTtl : age < FreshTtl;
    }
}
