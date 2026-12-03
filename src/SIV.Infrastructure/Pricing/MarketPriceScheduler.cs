using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;

namespace SIV.Infrastructure.Pricing;

/// <summary>
/// Dynamic, priority-driven lazy price scheduler with L1 memory cache, L2 SQLite SWR cache,
/// negative caching for unlisted items, in-flight deduplication, scope-based cancellation/deprioritization,
/// and batched SQLite write persistence.
/// </summary>
public sealed class MarketPriceScheduler : IDisposable
{
    private static readonly TimeSpan StaleTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan WriteFlushInterval = TimeSpan.FromMilliseconds(500);
    private const int WriteBatchMaxSize = 20;

    private sealed record CachedEntry(
        string MarketHashName,
        decimal? PriceUsd,
        string Source,
        DateTime UpdatedAtUtc,
        bool IsUnavailable);

    private sealed class PendingItem
    {
        public required string MarketHashName { get; init; }
        public uint AppId { get; set; }
        public bool ForceRefresh { get; set; }
        public bool InFlight { get; set; }
        public bool DemotedForRetry { get; set; }
        public int RetryCount { get; set; }
        public long Sequence { get; init; }
        public MarketPricePriority? DirectPriority { get; set; }
        public Dictionary<string, MarketPricePriority> ScopePriorities { get; } = new(StringComparer.Ordinal);
        public List<TaskCompletionSource<PriceResult?>> Waiters { get; } = [];

        public MarketPricePriority EffectivePriority
        {
            get
            {
                var best = DirectPriority ?? MarketPricePriority.Background;
                foreach (var p in ScopePriorities.Values)
                {
                    if (p < best)
                        best = p;
                }
                if (DemotedForRetry && best < MarketPricePriority.Prefetch)
                    return MarketPricePriority.Prefetch;
                return best;
            }
        }

        public bool HasInterest => ScopePriorities.Count > 0 || Waiters.Count > 0;
    }

    private readonly IPriceRepository _repo;
    private readonly IPriceProvider _priceProvider;
    private readonly ISettingsService _settings;
    private readonly CsgoTraderPriceFeed? _bulkFeed;
    private readonly ILogger _logger;
    private readonly Func<DateTime> _utcNow;

    private readonly ConcurrentDictionary<string, CachedEntry> _l1Cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _queueLock = new();
    private readonly Dictionary<string, PendingItem> _pendingByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _scopeMembers = new(StringComparer.Ordinal);
    private readonly PriorityQueue<(string Name, MarketPricePriority Priority), (int Priority, long Sequence)> _heap = new();
    private readonly SemaphoreSlim _workAvailable = new(0);
    private long _sequenceCounter;

    private readonly Channel<Price> _writeChannel = Channel.CreateUnbounded<Price>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _writeFlusherTask;
    private readonly object _workerStartLock = new();
    private List<Task>? _workerTasks;
    private int _disposed;

    public event Action<PriceResult>? OnPriceResolved;

    public MarketPriceScheduler(
        IPriceRepository repo,
        IPriceProvider priceProvider,
        ISettingsService settings,
        ILogger logger,
        CsgoTraderPriceFeed? bulkFeed = null,
        Func<DateTime>? utcNow = null)
    {
        _repo = repo;
        _priceProvider = priceProvider;
        _settings = settings;
        _bulkFeed = bulkFeed;
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);

        _writeFlusherTask = Task.Run(RunWriteFlusherAsync);
    }

    public int PendingCount
    {
        get { lock (_queueLock) return _pendingByName.Count; }
    }

    private TimeSpan FreshTtl => TimeSpan.FromHours(Math.Max(1, _settings.PriceCacheDurationHours));

    /// <summary>
    /// Fast batch lookup across L1 memory, L2 SQLite, and (if loaded &amp; enabled) CSGOTrader bulk feed.
    /// Returns both fresh and stale (within StaleTtl) prices immediately; fresh negative-cached items are
    /// included with <see cref="PriceResult.IsUnavailable"/> = true so callers avoid re-requesting them.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(
        IEnumerable<string> marketHashNames,
        int appId = CsgoTraderPriceFeed.Cs2AppId,
        bool includeStale = true,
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
                    results[name] = res;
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
                    row.IsUnavailable);

                _l1Cache[row.MarketHashName] = entry;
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
                        var entry = new CachedEntry(name, bulkPrice, CsgoTraderPriceFeed.SourceName, updatedAt, false);
                        _l1Cache.TryAdd(name, entry);
                        EnqueueDbWrite(name, bulkPrice, CsgoTraderPriceFeed.SourceName, (uint)appId, updatedAt, false);
                        results[name] = new PriceResult(name, bulkPrice, CsgoTraderPriceFeed.SourceName, updatedAt, FromCache: true);
                    }
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Ensures CSGOTrader bulk prices are downloaded/cached for CS2 and populates L1 + batched SQLite
    /// for any matching target items that lack a fresher live Steam Market price.
    /// </summary>
    public async Task<int> EnsureBulkPricesLoadedAsync(
        int appId = CsgoTraderPriceFeed.Cs2AppId,
        IEnumerable<string>? targetMarketHashNames = null,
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
                && string.Equals(l1.Source, _priceProvider.SourceName, StringComparison.OrdinalIgnoreCase)
                && (now - l1.UpdatedAtUtc) < freshTtl)
            {
                continue;
            }

            if (existingMap.TryGetValue(name, out var dbRow)
                && !dbRow.IsUnavailable
                && string.Equals(dbRow.Source, _priceProvider.SourceName, StringComparison.OrdinalIgnoreCase)
                && (now - DateTime.SpecifyKind(dbRow.UpdatedAt, DateTimeKind.Utc)) < freshTtl)
            {
                continue;
            }

            var entry = new CachedEntry(name, bulkPrice, CsgoTraderPriceFeed.SourceName, bulkUpdatedAt, false);
            _l1Cache[name] = entry;
            EnqueueDbWrite(name, bulkPrice, CsgoTraderPriceFeed.SourceName, (uint)appId, bulkUpdatedAt, false);
            applied++;

            NotifyResolved(new PriceResult(name, bulkPrice, CsgoTraderPriceFeed.SourceName, bulkUpdatedAt, FromCache: true));
        }

        return applied;
    }

    /// <summary>
    /// Updates the set of items requested by a UI scope (e.g. "inventory:visible", "casket:123:visible").
    /// Items removed from this scope are immediately dropped if no other scope or waiter needs them;
    /// newly added or higher-priority items are scheduled or promoted in the priority queue.
    /// </summary>
    public void UpdateScope(
        string scopeId,
        IReadOnlyCollection<string> marketHashNames,
        MarketPricePriority priority,
        int appId = CsgoTraderPriceFeed.Cs2AppId)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(scopeId))
            return;

        var newSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in marketHashNames)
        {
            if (!string.IsNullOrWhiteSpace(name))
                newSet.Add(name);
        }

        var now = _utcNow();
        var enqueuedAny = false;

        lock (_queueLock)
        {
            if (_scopeMembers.TryGetValue(scopeId, out var previousSet))
            {
                foreach (var oldName in previousSet)
                {
                    if (newSet.Contains(oldName))
                        continue;

                    if (_pendingByName.TryGetValue(oldName, out var oldItem))
                    {
                        oldItem.ScopePriorities.Remove(scopeId);
                        if (!oldItem.InFlight && !oldItem.HasInterest)
                            _pendingByName.Remove(oldName);
                    }
                }
            }

            if (newSet.Count == 0)
            {
                _scopeMembers.Remove(scopeId);
                return;
            }

            _scopeMembers[scopeId] = newSet;

            foreach (var name in newSet)
            {
                // Fast L1 skip for fresh prices and fresh negative cache entries.
                if (_l1Cache.TryGetValue(name, out var cached) && IsFreshEntry(cached, now))
                    continue;

                if (_pendingByName.TryGetValue(name, out var existing))
                {
                    var oldPriority = existing.EffectivePriority;
                    existing.ScopePriorities[scopeId] = priority;
                    var newPriority = existing.EffectivePriority;
                    if (!existing.InFlight && newPriority < oldPriority)
                    {
                        _heap.Enqueue((name, newPriority), ((int)newPriority, existing.Sequence));
                        enqueuedAny = true;
                    }
                }
                else
                {
                    var seq = Interlocked.Increment(ref _sequenceCounter);
                    var item = new PendingItem
                    {
                        MarketHashName = name,
                        AppId = (uint)appId,
                        Sequence = seq
                    };
                    item.ScopePriorities[scopeId] = priority;
                    _pendingByName[name] = item;
                    _heap.Enqueue((name, priority), ((int)priority, seq));
                    enqueuedAny = true;
                }
            }
        }

        if (enqueuedAny)
        {
            EnsureWorkersStarted();
            TrySignalWork();
        }
    }

    public void CancelScope(string scopeId)
    {
        if (string.IsNullOrWhiteSpace(scopeId))
            return;

        lock (_queueLock)
        {
            if (!_scopeMembers.Remove(scopeId, out var previousSet))
                return;

            foreach (var name in previousSet)
            {
                if (_pendingByName.TryGetValue(name, out var item))
                {
                    item.ScopePriorities.Remove(scopeId);
                    if (!item.InFlight && !item.HasInterest)
                        _pendingByName.Remove(name);
                }
            }
        }
    }

    /// <summary>
    /// Requests a single item price at the specified priority with in-flight deduplication and
    /// priority promotion. Returns immediately on a fresh cache hit unless <paramref name="forceRefresh"/> is true.
    /// </summary>
    public Task<PriceResult?> RequestPriorityPriceAsync(
        string marketHashName,
        MarketPricePriority priority,
        int appId = CsgoTraderPriceFeed.Cs2AppId,
        bool forceRefresh = false,
        CancellationToken ct = default)
        => RequestPriorityPriceCoreAsync(marketHashName, priority, appId, forceRefresh, skipCacheCheck: false, ct);

    internal async Task<PriceResult?> RequestPriorityPriceCoreAsync(
        string marketHashName,
        MarketPricePriority priority,
        int appId,
        bool forceRefresh,
        bool skipCacheCheck,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(marketHashName))
            return null;

        ct.ThrowIfCancellationRequested();

        if (!forceRefresh && !skipCacheCheck)
        {
            var cached = await GetCachedPricesAsync([marketHashName], appId, includeStale: false, ct)
                .ConfigureAwait(false);
            if (cached.TryGetValue(marketHashName, out var hit))
                return hit;
        }

        var tcs = new TaskCompletionSource<PriceResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signalWorker = false;

        lock (_queueLock)
        {
            if (_pendingByName.TryGetValue(marketHashName, out var existing))
            {
                var oldPriority = existing.EffectivePriority;
                existing.Waiters.Add(tcs);
                if (forceRefresh)
                    existing.ForceRefresh = true;
                if (priority == MarketPricePriority.Immediate)
                    existing.DemotedForRetry = false;
                if (!existing.DirectPriority.HasValue || priority < existing.DirectPriority.Value)
                    existing.DirectPriority = priority;

                var newPriority = existing.EffectivePriority;
                if (!existing.InFlight && newPriority < oldPriority)
                {
                    _heap.Enqueue((marketHashName, newPriority), ((int)newPriority, existing.Sequence));
                    signalWorker = true;
                }
            }
            else
            {
                var seq = Interlocked.Increment(ref _sequenceCounter);
                var item = new PendingItem
                {
                    MarketHashName = marketHashName,
                    AppId = (uint)appId,
                    ForceRefresh = forceRefresh,
                    DirectPriority = priority,
                    Sequence = seq
                };
                item.Waiters.Add(tcs);
                _pendingByName[marketHashName] = item;
                _heap.Enqueue((marketHashName, priority), ((int)priority, seq));
                signalWorker = true;
            }
        }

        if (signalWorker)
        {
            EnsureWorkersStarted();
            TrySignalWork();
        }

        if (!ct.CanBeCanceled)
            return await tcs.Task.ConfigureAwait(false);

        using var reg = ct.Register(() =>
        {
            lock (_queueLock)
            {
                if (_pendingByName.TryGetValue(marketHashName, out var pending))
                {
                    pending.Waiters.Remove(tcs);
                    if (pending.Waiters.Count == 0)
                        pending.DirectPriority = null;
                    if (!pending.InFlight && !pending.HasInterest)
                        _pendingByName.Remove(marketHashName);
                }
            }
            tcs.TrySetCanceled(ct);
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>Flushes any buffered SQLite writes immediately (useful on shutdown and in tests).</summary>
    public async Task FlushPendingWritesAsync(CancellationToken ct = default)
    {
        var batch = new List<Price>();
        while (_writeChannel.Reader.TryRead(out var item))
            batch.Add(item);

        if (batch.Count > 0)
            await _repo.UpsertPricesAsync(batch, ct).ConfigureAwait(false);
    }

    private void EnsureWorkersStarted()
    {
        if (_workerTasks is not null)
            return;

        lock (_workerStartLock)
        {
            if (_workerTasks is not null)
                return;

            var workerCount = Math.Clamp(_settings.PriceMaxConcurrency, 1, 4);
            _workerTasks = new List<Task>(workerCount);
            for (var i = 0; i < workerCount; i++)
                _workerTasks.Add(Task.Run(RunWorkerAsync));
        }
    }

    private async Task RunWorkerAsync()
    {
        var ct = _disposeCts.Token;

        while (!ct.IsCancellationRequested)
        {
            PendingItem? workItem = TryDequeueNext();
            if (workItem is null)
            {
                try
                {
                    await _workAvailable.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            await ProcessWorkItemAsync(workItem, ct).ConfigureAwait(false);
        }
    }

    private PendingItem? TryDequeueNext()
    {
        lock (_queueLock)
        {
            while (_heap.TryDequeue(out var entry, out _))
            {
                if (!_pendingByName.TryGetValue(entry.Name, out var item))
                    continue;

                if (item.InFlight)
                    continue;

                if (!item.HasInterest)
                {
                    _pendingByName.Remove(entry.Name);
                    continue;
                }

                var effective = item.EffectivePriority;
                if (entry.Priority < effective)
                {
                    // Item was demoted (e.g. higher-priority scope cancelled while lower-priority interest remains).
                    _heap.Enqueue((entry.Name, effective), ((int)effective, item.Sequence));
                    continue;
                }

                // Skip stale lower-priority heap duplicates superseded by an earlier promotion.
                if (entry.Priority > effective)
                    continue;

                item.InFlight = true;
                return item;
            }
        }

        return null;
    }

    private async Task ProcessWorkItemAsync(PendingItem item, CancellationToken ct)
    {
        var name = item.MarketHashName;

        try
        {
            // Double-check cache (L1 + L2 + bulk feed) before hitting Steam Market HTTP.
            if (!item.ForceRefresh)
            {
                var cached = await GetCachedPricesAsync([name], (int)item.AppId, includeStale: false, ct)
                    .ConfigureAwait(false);
                if (cached.TryGetValue(name, out var hit))
                {
                    CompleteItem(item, hit, notifyEvent: false);
                    return;
                }
            }

            var results = await _priceProvider.GetPricesAsync([name], ct).ConfigureAwait(false);
            var result = results.FirstOrDefault();
            var now = _utcNow();

            if (result?.PriceUSD is { } price && price > 0)
            {
                var source = result.Source ?? _priceProvider.SourceName;
                var resolved = result with { Source = source, UpdatedAt = now, FromCache = false, IsUnavailable = false, IsStale = false };
                _l1Cache[name] = new CachedEntry(name, price, source, now, IsUnavailable: false);
                EnqueueDbWrite(name, price, source, item.AppId, now, isUnavailable: false);
                CompleteItem(item, resolved, notifyEvent: true);
                return;
            }

            if (result?.IsUnavailable == true)
            {
                var source = result.Source ?? _priceProvider.SourceName;
                var unavailable = result with { PriceUSD = null, Source = source, UpdatedAt = now, FromCache = false, IsUnavailable = true, IsStale = false };
                _l1Cache[name] = new CachedEntry(name, null, source, now, IsUnavailable: true);
                EnqueueDbWrite(name, 0m, source, item.AppId, now, isUnavailable: true);
                CompleteItem(item, unavailable, notifyEvent: true);
                return;
            }

            // Transient failure (network / 502 / HTML) — retry up to configured limit at lower priority.
            RequeueOrFail(item, isRateLimit: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            CompleteItem(item, null, notifyEvent: false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _logger.LogDebug("Rate limited fetching '{Name}' — re-queuing behind global cooldown", name);
            RequeueOrFail(item, isRateLimit: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Transient error fetching price for '{Name}'", name);
            RequeueOrFail(item, isRateLimit: false);
        }
    }

    private void RequeueOrFail(PendingItem item, bool isRateLimit)
    {
        var maxRetries = Math.Max(1, _settings.PriceMaxConsecutiveFailures);
        var requeued = false;
        List<TaskCompletionSource<PriceResult?>>? waitersToFail = null;

        lock (_queueLock)
        {
            item.InFlight = false;

            if (!item.HasInterest)
            {
                _pendingByName.Remove(item.MarketHashName);
                return;
            }

            if (!isRateLimit)
                item.RetryCount++;

            if (isRateLimit || item.RetryCount < maxRetries)
            {
                if (!isRateLimit)
                    item.DemotedForRetry = true;
                var priority = item.EffectivePriority;
                _heap.Enqueue((item.MarketHashName, priority), ((int)priority, item.Sequence));
                requeued = true;
            }
            else
            {
                _pendingByName.Remove(item.MarketHashName);
                waitersToFail = [.. item.Waiters];
                item.Waiters.Clear();
            }
        }

        if (requeued)
        {
            TrySignalWork();
        }
        else if (waitersToFail is not null)
        {
            foreach (var waiter in waitersToFail)
                waiter.TrySetResult(null);
        }
    }

    private void CompleteItem(PendingItem item, PriceResult? result, bool notifyEvent)
    {
        List<TaskCompletionSource<PriceResult?>> waiters;
        lock (_queueLock)
        {
            item.InFlight = false;
            _pendingByName.Remove(item.MarketHashName);
            waiters = [.. item.Waiters];
            item.Waiters.Clear();
        }

        foreach (var waiter in waiters)
            waiter.TrySetResult(result);

        if (notifyEvent && result is not null)
            NotifyResolved(result);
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

    private void EnqueueDbWrite(string name, decimal priceUsd, string source, uint appId, DateTime updatedAtUtc, bool isUnavailable)
    {
        var encoded = Uri.EscapeDataString(name);
        var url = string.Equals(source, CsgoTraderPriceFeed.SourceName, StringComparison.OrdinalIgnoreCase)
            ? CsgoTraderPriceFeed.FeedUrl
            : $"https://steamcommunity.com/market/priceoverview/?appid={appId}&currency=1&country=US&market_hash_name={encoded}";

        _writeChannel.Writer.TryWrite(new Price
        {
            MarketHashName = name,
            PriceUSD = priceUsd,
            Source = source,
            RequestUrl = url,
            UpdatedAt = updatedAtUtc,
            IsUnavailable = isUnavailable
        });
    }

    private async Task RunWriteFlusherAsync()
    {
        var ct = _disposeCts.Token;
        var batch = new List<Price>(WriteBatchMaxSize);

        try
        {
            while (await _writeChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < WriteBatchMaxSize && _writeChannel.Reader.TryRead(out var item))
                    batch.Add(item);

                if (batch.Count < WriteBatchMaxSize)
                {
                    try
                    {
                        await Task.Delay(WriteFlushInterval, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Flush remaining items before exiting.
                    }

                    while (batch.Count < WriteBatchMaxSize && _writeChannel.Reader.TryRead(out var more))
                        batch.Add(more);
                }

                if (batch.Count > 0)
                {
                    try
                    {
                        await _repo.UpsertPricesAsync(batch, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to flush {Count} buffered price writes to SQLite", batch.Count);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Drain any remaining writes on disposal.
            batch.Clear();
            while (_writeChannel.Reader.TryRead(out var leftover))
                batch.Add(leftover);

            if (batch.Count > 0)
            {
                try
                {
                    await _repo.UpsertPricesAsync(batch, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort flush during shutdown.
                }
            }
        }
    }

    private void NotifyResolved(PriceResult result)
    {
        try
        {
            OnPriceResolved?.Invoke(result);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "OnPriceResolved subscriber threw for '{Name}'", result.MarketHashName);
        }
    }

    private void TrySignalWork()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            _workAvailable.Release();
        }
        catch (ObjectDisposedException)
        {
            // Ignore benign race with concurrent Dispose().
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _writeChannel.Writer.TryComplete();
        _disposeCts.Cancel();

        List<TaskCompletionSource<PriceResult?>> pendingWaiters = [];
        lock (_queueLock)
        {
            foreach (var item in _pendingByName.Values)
                pendingWaiters.AddRange(item.Waiters);
            _pendingByName.Clear();
            _scopeMembers.Clear();
            _heap.Clear();
        }
        foreach (var waiter in pendingWaiters)
            waiter.TrySetCanceled();

        List<Task>? workers;
        lock (_workerStartLock)
            workers = _workerTasks;

        try
        {
            if (workers is { Count: > 0 })
                Task.WhenAll(workers).Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore worker shutdown cancellation/timeout errors.
        }

        try
        {
            _writeFlusherTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown wait errors.
        }

        _disposeCts.Dispose();
        _workAvailable.Dispose();
    }
}
