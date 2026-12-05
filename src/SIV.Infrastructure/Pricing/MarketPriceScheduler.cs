using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using System.Net;

namespace SIV.Infrastructure.Pricing;

/// <summary>
/// Dynamic, priority-driven lazy price scheduler with bounded L1 memory cache, L2 SQLite SWR cache,
/// negative caching for unlisted items, in-flight deduplication, per-item cancellation propagation,
/// scope-based deprioritization, live settings updates, and batched SQLite write persistence.
/// </summary>
public sealed class MarketPriceScheduler : IDisposable
{
    private const int MaxWorkerConcurrency = 4;
    private const int MaxRateLimitRetries = 6;

    private sealed class PendingItem
    {
        public required string MarketHashName { get; init; }
        public uint AppId { get; set; }
        public bool ForceRefresh { get; set; }
        public bool InFlight { get; set; }
        public bool WaitingRetryDelay { get; set; }
        public bool DemotedForRetry { get; set; }
        public int RetryCount { get; set; }
        public int RateLimitRetryCount { get; set; }
        public long Sequence { get; init; }
        public CancellationTokenSource? InFlightCts { get; set; }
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

    private readonly IPriceProvider _priceProvider;
    private readonly ISettingsService _settings;
    private readonly ILogger _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly PriceWriteBuffer _writeBuffer;
    private readonly PriceCacheStore _cache;

    private readonly object _queueLock = new();
    private readonly Dictionary<string, PendingItem> _pendingByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _scopeMembers = new(StringComparer.Ordinal);
    private readonly PriorityQueue<(string Name, MarketPricePriority Priority), (int Priority, long Sequence)> _heap = new();
    private readonly SemaphoreSlim _workAvailable = new(0);
    private long _sequenceCounter;

    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _workerStartLock = new();
    private readonly List<(int Slot, Task Task)> _workers = [];
    private bool _workersStarted;
    private int _targetWorkerCount;
    private int _disposed;

    public event Action<PriceResult>? OnPriceResolved;

    public MarketPriceScheduler(
        IPriceRepository repo,
        IPriceProvider priceProvider,
        ISettingsService settings,
        ILogger logger,
        CsgoTraderPriceFeed? bulkFeed = null,
        Func<DateTime>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _priceProvider = priceProvider ?? throw new ArgumentNullException(nameof(priceProvider));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
        _delayAsync = delayAsync ?? (static (ts, token) => Task.Delay(ts, token));

        _writeBuffer = new PriceWriteBuffer(repo, logger);
        _cache = new PriceCacheStore(repo, settings, bulkFeed, _writeBuffer, _utcNow);
        _targetWorkerCount = Math.Clamp(_settings.PriceMaxConcurrency, 1, MaxWorkerConcurrency);

        _settings.SettingsChanged += HandleSettingsChanged;
    }

    public int PendingCount
    {
        get { lock (_queueLock) return _pendingByName.Count; }
    }

    public int TargetWorkerCount => Volatile.Read(ref _targetWorkerCount);

    /// <summary>Clears the in-memory L1 price cache and discards any buffered unwritten SQLite rows.</summary>
    public void ClearCache() => _cache.Clear();

    /// <summary>
    /// Fast batch lookup across L1 memory, L2 SQLite, and (if loaded &amp; enabled) CSGOTrader bulk feed.
    /// Returns both fresh and stale (within StaleTtl) prices immediately; fresh negative-cached items are
    /// included with <see cref="PriceResult.IsUnavailable"/> = true so callers avoid re-requesting them.
    /// </summary>
    public Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(
        IEnumerable<string> marketHashNames,
        int appId = CsgoTraderPriceFeed.Cs2AppId,
        bool includeStale = true,
        CancellationToken ct = default)
        => _cache.GetCachedPricesAsync(marketHashNames, appId, includeStale, ct);

    /// <summary>
    /// Ensures CSGOTrader bulk prices are downloaded/cached for CS2 and populates L1 + batched SQLite
    /// for any matching target items that lack a fresher live Steam Market price.
    /// </summary>
    public Task<int> EnsureBulkPricesLoadedAsync(
        int appId = CsgoTraderPriceFeed.Cs2AppId,
        IEnumerable<string>? targetMarketHashNames = null,
        CancellationToken ct = default)
        => _cache.EnsureBulkPricesLoadedAsync(appId, targetMarketHashNames, _priceProvider.SourceName, NotifyResolved, ct);

    /// <summary>
    /// Updates the set of items requested by a UI scope (e.g. "inventory:visible", "casket:123:visible").
    /// Items removed from this scope are immediately dropped (or canceled if in-flight) when no other scope or waiter needs them;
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
        List<CancellationTokenSource>? toCancel = null;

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
                        CleanupOrCancelIfNoInterestLocked(oldItem, ref toCancel);
                    }
                }
            }

            if (newSet.Count == 0)
            {
                _scopeMembers.Remove(scopeId);
                CompactHeapIfBloatedLocked();
            }
            else
            {
                _scopeMembers[scopeId] = newSet;

                foreach (var name in newSet)
                {
                    if (_cache.IsFreshInL1(name, now))
                        continue;

                    if (_pendingByName.TryGetValue(name, out var existing))
                    {
                        var oldPriority = existing.EffectivePriority;
                        existing.ScopePriorities[scopeId] = priority;
                        var newPriority = existing.EffectivePriority;
                        if (!existing.InFlight && !existing.WaitingRetryDelay && newPriority < oldPriority)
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

                CompactHeapIfBloatedLocked();
            }
        }

        CancelSafe(toCancel);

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

        List<CancellationTokenSource>? toCancel = null;

        lock (_queueLock)
        {
            if (!_scopeMembers.Remove(scopeId, out var previousSet))
                return;

            foreach (var name in previousSet)
            {
                if (_pendingByName.TryGetValue(name, out var item))
                {
                    item.ScopePriorities.Remove(scopeId);
                    CleanupOrCancelIfNoInterestLocked(item, ref toCancel);
                }
            }

            CompactHeapIfBloatedLocked();
        }

        CancelSafe(toCancel);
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
            var cached = await _cache.GetCachedPricesAsync([marketHashName], appId, includeStale: false, ct)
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
                {
                    existing.DemotedForRetry = false;
                    if (existing.WaitingRetryDelay)
                    {
                        existing.WaitingRetryDelay = false;
                        signalWorker = true;
                    }
                }
                if (!existing.DirectPriority.HasValue || priority < existing.DirectPriority.Value)
                    existing.DirectPriority = priority;

                var newPriority = existing.EffectivePriority;
                if (!existing.InFlight && !existing.WaitingRetryDelay && (newPriority < oldPriority || signalWorker))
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
            List<CancellationTokenSource>? toCancel = null;
            lock (_queueLock)
            {
                if (_pendingByName.TryGetValue(marketHashName, out var pending))
                {
                    pending.Waiters.Remove(tcs);
                    if (pending.Waiters.Count == 0)
                        pending.DirectPriority = null;
                    CleanupOrCancelIfNoInterestLocked(pending, ref toCancel);
                }
            }
            CancelSafe(toCancel);
            tcs.TrySetCanceled(ct);
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>Flushes any buffered SQLite writes immediately (useful on shutdown and in tests).</summary>
    public Task FlushPendingWritesAsync(CancellationToken ct = default)
        => _writeBuffer.FlushAsync(ct);

    private void HandleSettingsChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var desired = Math.Clamp(_settings.PriceMaxConcurrency, 1, MaxWorkerConcurrency);
        Volatile.Write(ref _targetWorkerCount, desired);

        lock (_workerStartLock)
        {
            if (_workersStarted)
                SpawnMissingWorkersLocked(desired);
        }

        // Wake idle workers so any excess worker slot above desired can exit cleanly.
        TrySignalWork();
    }

    private void EnsureWorkersStarted()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_workerStartLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _workersStarted = true;
            var desired = Math.Clamp(_settings.PriceMaxConcurrency, 1, MaxWorkerConcurrency);
            Volatile.Write(ref _targetWorkerCount, desired);
            SpawnMissingWorkersLocked(desired);
        }
    }

    private void SpawnMissingWorkersLocked(int desiredCount)
    {
        // Prune already-completed workers first.
        _workers.RemoveAll(static w => w.Task.IsCompleted);

        var occupiedSlots = new HashSet<int>();
        foreach (var (slot, _) in _workers)
            occupiedSlots.Add(slot);

        var shutdownCt = _disposeCts.Token;
        for (var slot = 0; slot < desiredCount; slot++)
        {
            if (occupiedSlots.Contains(slot))
                continue;

            var capturedSlot = slot;
            _workers.Add((capturedSlot, Task.Run(() => RunWorkerAsync(capturedSlot, shutdownCt))));
        }
    }

    private async Task RunWorkerAsync(int workerSlot, CancellationToken shutdownCt)
    {
        while (!shutdownCt.IsCancellationRequested && workerSlot < Volatile.Read(ref _targetWorkerCount))
        {
            var dequeued = TryDequeueNext(shutdownCt);
            if (dequeued is null)
            {
                try
                {
                    await _workAvailable.WaitAsync(shutdownCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            await ProcessWorkItemAsync(dequeued.Value.Item, dequeued.Value.ItemToken, shutdownCt).ConfigureAwait(false);
        }
    }

    private (PendingItem Item, CancellationToken ItemToken)? TryDequeueNext(CancellationToken shutdownCt)
    {
        lock (_queueLock)
        {
            while (_heap.TryDequeue(out var entry, out _))
            {
                if (!_pendingByName.TryGetValue(entry.Name, out var item))
                    continue;

                if (item.InFlight || item.WaitingRetryDelay)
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
                item.InFlightCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
                return (item, item.InFlightCts.Token);
            }
        }

        return null;
    }

    private async Task ProcessWorkItemAsync(PendingItem item, CancellationToken itemCt, CancellationToken shutdownCt)
    {
        var name = item.MarketHashName;

        try
        {
            bool initialForceRefresh;
            lock (_queueLock)
                initialForceRefresh = item.ForceRefresh;

            // Double-check cache (L1 + L2 + bulk feed) before hitting Steam Market HTTP.
            if (!initialForceRefresh)
            {
                var cached = await _cache.GetCachedPricesAsync([name], (int)item.AppId, includeStale: false, itemCt)
                    .ConfigureAwait(false);
                if (cached.TryGetValue(name, out var hit))
                {
                    // Re-check under lock in case a concurrent caller upgraded ForceRefresh while cache lookup ran.
                    bool upgradedToForceRefresh;
                    bool hasScopeInterest;
                    lock (_queueLock)
                    {
                        upgradedToForceRefresh = item.ForceRefresh;
                        hasScopeInterest = item.ScopePriorities.Count > 0;
                    }

                    if (!upgradedToForceRefresh)
                    {
                        CompleteItem(item, hit, notifyEvent: hasScopeInterest);
                        return;
                    }
                }
            }

            var results = await _priceProvider.GetPricesAsync([name], itemCt).ConfigureAwait(false);
            var result = results.Count > 0 ? results[0] : null;
            var now = _utcNow();

            if (result?.PriceUSD is { } price && price > 0)
            {
                var source = result.Source ?? _priceProvider.SourceName;
                var resolved = result with { Source = source, UpdatedAt = now, FromCache = false, IsUnavailable = false, IsStale = false };
                _cache.StoreLivePrice(name, price, source, item.AppId, now);
                CompleteItem(item, resolved, notifyEvent: true);
                return;
            }

            if (result?.IsUnavailable == true)
            {
                var source = result.Source ?? _priceProvider.SourceName;
                var unavailable = result with { PriceUSD = null, Source = source, UpdatedAt = now, FromCache = false, IsUnavailable = true, IsStale = false };
                _cache.StoreUnavailable(name, source, item.AppId, now);
                CompleteItem(item, unavailable, notifyEvent: true);
                return;
            }

            // Transient failure (network / 502 / HTML) — retry up to configured limit at lower priority.
            RequeueOrFail(item, isRateLimit: false);
        }
        catch (OperationCanceledException) when (shutdownCt.IsCancellationRequested)
        {
            CompleteItem(item, null, notifyEvent: false);
        }
        catch (OperationCanceledException) when (itemCt.IsCancellationRequested)
        {
            // All callers/scopes dropped interest while in-flight; check if new interest arrived concurrently.
            var requeued = false;
            lock (_queueLock)
            {
                item.InFlight = false;
                if (!item.HasInterest)
                {
                    _pendingByName.Remove(name);
                }
                else
                {
                    var priority = item.EffectivePriority;
                    _heap.Enqueue((name, priority), ((int)priority, item.Sequence));
                    requeued = true;
                }
            }

            if (requeued)
                TrySignalWork();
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
        finally
        {
            CancellationTokenSource? ctsToDispose;
            lock (_queueLock)
            {
                ctsToDispose = item.InFlightCts;
                item.InFlightCts = null;
            }
            ctsToDispose?.Dispose();
        }
    }

    private void RequeueOrFail(PendingItem item, bool isRateLimit)
    {
        var maxRetries = Math.Max(1, _settings.PriceMaxConsecutiveFailures);
        var retryDelaySeconds = Math.Clamp(_settings.PriceRetryDelaySeconds, 0, 120);
        var requeueImmediately = false;
        var scheduleDelayedRequeue = false;
        List<TaskCompletionSource<PriceResult?>>? waitersToFail = null;

        lock (_queueLock)
        {
            item.InFlight = false;

            if (!item.HasInterest)
            {
                _pendingByName.Remove(item.MarketHashName);
                return;
            }

            if (isRateLimit)
                item.RateLimitRetryCount++;
            else
                item.RetryCount++;

            var shouldRequeue = isRateLimit
                ? item.RateLimitRetryCount < MaxRateLimitRetries
                : item.RetryCount < maxRetries;

            if (shouldRequeue)
            {
                if (!isRateLimit)
                    item.DemotedForRetry = true;

                if (isRateLimit || retryDelaySeconds <= 0)
                {
                    var priority = item.EffectivePriority;
                    _heap.Enqueue((item.MarketHashName, priority), ((int)priority, item.Sequence));
                    requeueImmediately = true;
                }
                else
                {
                    item.WaitingRetryDelay = true;
                    scheduleDelayedRequeue = true;
                }
            }
            else
            {
                _pendingByName.Remove(item.MarketHashName);
                waitersToFail = [.. item.Waiters];
                item.Waiters.Clear();
            }
        }

        if (requeueImmediately)
        {
            TrySignalWork();
        }
        else if (scheduleDelayedRequeue)
        {
            ScheduleDelayedRequeue(item, TimeSpan.FromSeconds(retryDelaySeconds));
        }
        else if (waitersToFail is not null)
        {
            foreach (var waiter in waitersToFail)
                waiter.TrySetResult(null);
        }
    }

    private void ScheduleDelayedRequeue(PendingItem item, TimeSpan delay)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        CancellationToken ct;
        try
        {
            ct = _disposeCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _delayAsync(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var requeued = false;
            lock (_queueLock)
            {
                if (!item.WaitingRetryDelay)
                    return;

                item.WaitingRetryDelay = false;
                if (_pendingByName.TryGetValue(item.MarketHashName, out var current)
                    && ReferenceEquals(current, item)
                    && !item.InFlight
                    && item.HasInterest)
                {
                    var priority = item.EffectivePriority;
                    _heap.Enqueue((item.MarketHashName, priority), ((int)priority, item.Sequence));
                    requeued = true;
                }
            }

            if (requeued)
                TrySignalWork();
        });
    }

    private void CompleteItem(PendingItem item, PriceResult? result, bool notifyEvent)
    {
        List<TaskCompletionSource<PriceResult?>> waiters;
        lock (_queueLock)
        {
            item.InFlight = false;
            item.WaitingRetryDelay = false;
            _pendingByName.Remove(item.MarketHashName);
            waiters = [.. item.Waiters];
            item.Waiters.Clear();
        }

        foreach (var waiter in waiters)
            waiter.TrySetResult(result);

        if (notifyEvent && result is not null)
            NotifyResolved(result);
    }

    private void CleanupOrCancelIfNoInterestLocked(PendingItem item, ref List<CancellationTokenSource>? toCancel)
    {
        if (item.HasInterest)
            return;

        if (!item.InFlight)
        {
            item.WaitingRetryDelay = false;
            _pendingByName.Remove(item.MarketHashName);
        }
        else if (item.InFlightCts is { } inflightCts)
        {
            toCancel ??= [];
            toCancel.Add(inflightCts);
        }
    }

    private void CompactHeapIfBloatedLocked()
    {
        if (_heap.Count <= 64 || _heap.Count <= _pendingByName.Count * 4)
            return;

        _heap.Clear();
        foreach (var pending in _pendingByName.Values)
        {
            if (!pending.InFlight && !pending.WaitingRetryDelay && pending.HasInterest)
            {
                var priority = pending.EffectivePriority;
                _heap.Enqueue((pending.MarketHashName, priority), ((int)priority, pending.Sequence));
            }
        }
    }

    private static void CancelSafe(List<CancellationTokenSource>? ctsList)
    {
        if (ctsList is null)
            return;

        foreach (var cts in ctsList)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void NotifyResolved(PriceResult result)
    {
        var handlers = OnPriceResolved;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<PriceResult>)handler)(result);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "OnPriceResolved subscriber threw for '{Name}'", result.MarketHashName);
            }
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

        _settings.SettingsChanged -= HandleSettingsChanged;
        _disposeCts.Cancel();

        List<TaskCompletionSource<PriceResult?>> pendingWaiters = [];
        List<CancellationTokenSource> inFlightCts = [];
        lock (_queueLock)
        {
            foreach (var item in _pendingByName.Values)
            {
                pendingWaiters.AddRange(item.Waiters);
                if (item.InFlightCts is not null)
                    inFlightCts.Add(item.InFlightCts);
            }
            _pendingByName.Clear();
            _scopeMembers.Clear();
            _heap.Clear();
        }

        CancelSafe(inFlightCts);

        foreach (var waiter in pendingWaiters)
            waiter.TrySetCanceled();

        List<Task> workerTasks;
        lock (_workerStartLock)
            workerTasks = _workers.Select(static w => w.Task).ToList();

        try
        {
            if (workerTasks.Count > 0)
                Task.WhenAll(workerTasks).Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore worker shutdown cancellation/timeout errors.
        }

        _writeBuffer.Dispose();
        _disposeCts.Dispose();
        _workAvailable.Dispose();
    }
}
