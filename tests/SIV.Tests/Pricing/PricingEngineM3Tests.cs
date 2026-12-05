using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Infrastructure.Persistence;
using SIV.Infrastructure.Pricing;
using SIV.Infrastructure.Settings;
using System.Collections.Concurrent;
using System.Net;
using Xunit;

namespace SIV.Tests.Pricing;

public sealed class PricingEngineM3Tests : IDisposable
{
    private readonly string _tempDir;
    private readonly PriceRepository _repo;

    public PricingEngineM3Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-pricing-m3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new PriceRepository(Path.Combine(_tempDir, "m3.db"));
        _repo.Initialize();
    }

    public void Dispose()
    {
        _repo.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task MarketPriceScheduler_InFlightForceRefreshUpgrade_BypassesL2CacheHitAndFetchesLive()
    {
        var now = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        await _repo.UpsertPriceAsync(new Price
        {
            MarketHashName = "AWP | Asiimov (Field-Tested)",
            PriceUSD = 95.00m,
            Source = "steam_market",
            UpdatedAt = now.AddMinutes(-10)
        });

        var dbLookupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dbLookupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedRepo = new GatedPriceRepository(_repo, dbLookupEntered, dbLookupGate);

        var liveCalls = 0;
        var provider = new FakePriceProvider((name, _) =>
        {
            Interlocked.Increment(ref liveCalls);
            return Task.FromResult(new PriceResult(name, 110.25m, "steam_market", now));
        });

        using var settings = new JsonSettingsService(_tempDir) { UseBulkPriceFeed = false, PriceMaxConcurrency = 1 };
        using var scheduler = new MarketPriceScheduler(gatedRepo, provider, settings, NullLogger.Instance, utcNow: () => now);

        // Start a non-forced scope request so worker enters L2 DB lookup and blocks on dbLookupGate.
        scheduler.UpdateScope("visible", ["AWP | Asiimov (Field-Tested)"], MarketPricePriority.Visible);
        await dbLookupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While L2 lookup is in-flight, upgrade the same item to ForceRefresh = true.
        var forcedTask = scheduler.RequestPriorityPriceAsync(
            "AWP | Asiimov (Field-Tested)",
            MarketPricePriority.Immediate,
            forceRefresh: true);

        dbLookupGate.SetResult();

        var resolved = await forcedTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(resolved);
        Assert.Equal(110.25m, resolved.PriceUSD);
        Assert.False(resolved.FromCache);
        Assert.Equal(1, liveCalls);
    }

    [Fact]
    public async Task MarketPriceScheduler_L2CacheHit_NotifiesScopeViaOnPriceResolved()
    {
        var now = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        await _repo.UpsertPriceAsync(new Price
        {
            MarketHashName = "M4A1-S | Printstream (Minimal Wear)",
            PriceUSD = 240.00m,
            Source = "steam_market",
            UpdatedAt = now.AddMinutes(-30)
        });

        var providerCalls = 0;
        var provider = new FakePriceProvider((name, _) =>
        {
            Interlocked.Increment(ref providerCalls);
            return Task.FromResult(new PriceResult(name, 999.00m, "steam_market", now));
        });

        var resolvedTcs = new TaskCompletionSource<PriceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var settings = new JsonSettingsService(_tempDir) { UseBulkPriceFeed = false };
        using var scheduler = new MarketPriceScheduler(_repo, provider, settings, NullLogger.Instance, utcNow: () => now);
        scheduler.OnPriceResolved += r => resolvedTcs.TrySetResult(r);

        // Item is NOT in L1, IS fresh in L2 -> UpdateScope should notify UI via OnPriceResolved with 0 HTTP calls.
        scheduler.UpdateScope("visible", ["M4A1-S | Printstream (Minimal Wear)"], MarketPricePriority.Visible);

        var resolved = await resolvedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(240.00m, resolved.PriceUSD);
        Assert.True(resolved.FromCache);
        Assert.Equal(0, providerCalls);
    }

    [Fact]
    public async Task MarketPriceScheduler_PersistentHttp429_TerminatesAtBoundedRetryCap()
    {
        var attempts = 0;
        var provider = new FakePriceProvider((_, _) =>
        {
            Interlocked.Increment(ref attempts);
            throw new HttpRequestException("Rate limited", null, HttpStatusCode.TooManyRequests);
        });

        using var settings = new JsonSettingsService(_tempDir)
        {
            UseBulkPriceFeed = false,
            PriceMaxConsecutiveFailures = 1,
            PriceRetryDelaySeconds = 1
        };
        using var scheduler = new MarketPriceScheduler(
            _repo,
            provider,
            settings,
            NullLogger.Instance,
            delayAsync: (_, _) => Task.CompletedTask);

        var result = await scheduler.RequestPriorityPriceAsync("Perma429 Item", MarketPricePriority.Immediate)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(result);
        Assert.Equal(6, attempts);
    }

    [Fact]
    public async Task MarketPriceScheduler_CallerCancellation_AbortsInFlightProviderCallImmediately()
    {
        var enteredProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var provider = new FakePriceProvider(async (name, ct) =>
        {
            enteredProvider.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                providerCanceled.TrySetResult();
                throw;
            }
            return new PriceResult(name, 1m, "steam_market", DateTime.UtcNow);
        });

        using var settings = new JsonSettingsService(_tempDir) { UseBulkPriceFeed = false };
        using var scheduler = new MarketPriceScheduler(_repo, provider, settings, NullLogger.Instance);

        using var cts = new CancellationTokenSource();
        var task = scheduler.RequestPriorityPriceAsync("Slow Item", MarketPricePriority.Immediate, ct: cts.Token);

        await enteredProvider.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        await providerCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task MarketPriceScheduler_TransientError_UsesPriceRetryDelaySecondsBeforeRetrying()
    {
        var recordedDelays = new ConcurrentQueue<TimeSpan>();
        var attempts = 0;

        var provider = new FakePriceProvider((name, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return Task.FromResult(new PriceResult(name, null, null, IsUnavailable: false));

            return Task.FromResult(new PriceResult(name, 7.50m, "steam_market", DateTime.UtcNow));
        });

        using var settings = new JsonSettingsService(_tempDir)
        {
            UseBulkPriceFeed = false,
            PriceMaxConsecutiveFailures = 3,
            PriceRetryDelaySeconds = 12
        };
        using var scheduler = new MarketPriceScheduler(
            _repo,
            provider,
            settings,
            NullLogger.Instance,
            delayAsync: (delay, _) =>
            {
                recordedDelays.Enqueue(delay);
                return Task.CompletedTask;
            });

        var result = await scheduler.RequestPriorityPriceAsync("Flaky Item", MarketPricePriority.Immediate)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(result);
        Assert.Equal(7.50m, result.PriceUSD);
        Assert.Equal(2, attempts);
        Assert.Contains(TimeSpan.FromSeconds(12), recordedDelays);
    }

    [Fact]
    public async Task SettingsChanged_LiveReconfiguresAdaptiveRateLimiterAndSchedulerConcurrency()
    {
        using var settings = new JsonSettingsService(_tempDir)
        {
            PriceRequestDelayMs = 2500,
            PriceMaxConcurrency = 1,
            UseBulkPriceFeed = false
        };

        using var limiter = new AdaptiveRateLimiter(settings);
        var provider = new FakePriceProvider((name, _) => Task.FromResult(new PriceResult(name, 1m, "steam_market", DateTime.UtcNow)));
        using var scheduler = new MarketPriceScheduler(_repo, provider, settings, NullLogger.Instance);

        Assert.Equal(2500, limiter.CurrentDelayMs);
        Assert.Equal(1, scheduler.TargetWorkerCount);

        settings.PriceRequestDelayMs = 4500;
        settings.PriceMaxConcurrency = 3;
        await settings.SaveAsync();

        Assert.Equal(4500, limiter.CurrentDelayMs);
        Assert.Equal(3, scheduler.TargetWorkerCount);
    }

    [Fact]
    public async Task PricingService_StartPriceFetchAsync_EmitsMonotonicProgressAndClearsL1OnCacheCleared()
    {
        using var settings = new JsonSettingsService(_tempDir)
        {
            UseBulkPriceFeed = false,
            PriceMaxConcurrency = 2
        };

        var limiter = new AdaptiveRateLimiter(10, 10, 100, delayAsync: (_, _) => Task.CompletedTask);
        var provider = new FakePriceProvider((name, _) => Task.FromResult(new PriceResult(name, 4.20m, "steam_market", DateTime.UtcNow)));
        var cacheMgr = new FakeCacheManagementService();

        using var svc = new PricingService(_repo, provider, limiter, settings, NullLogger<PricingService>.Instance, bulkFeed: null, cacheManagement: cacheMgr);

        var progressEvents = new List<PriceFetchProgress>();
        var progressGate = new object();
        svc.OnProgressChanged += p =>
        {
            lock (progressGate)
                progressEvents.Add(p);
        };

        var names = Enumerable.Range(1, 20).Select(i => $"Case #{i:D2}").ToList();
        await svc.StartPriceFetchAsync(730, names);

        Assert.NotEmpty(progressEvents);
        var lastProcessed = -1;
        foreach (var p in progressEvents)
        {
            var processed = p.FetchedItems + p.FailedItems;
            Assert.True(processed >= lastProcessed, $"Progress went backwards: {processed} < {lastProcessed}");
            lastProcessed = processed;
        }

        Assert.Equal(SessionStatus.Completed, progressEvents[^1].Status);
        Assert.Equal(20, progressEvents[^1].FetchedItems);
        Assert.Equal(0, progressEvents[^1].FailedItems);

        // Verify L1 cache hits before clear, then misses after CacheScope.Prices + DB clear.
        var cachedBefore = await svc.GetCachedPricesAsync(["Case #01"]);
        Assert.True(cachedBefore.ContainsKey("Case #01"));

        await _repo.ClearAllAsync();
        cacheMgr.RaiseCleared(CacheScope.Prices);

        var cachedAfter = await svc.GetCachedPricesAsync(["Case #01"]);
        Assert.Empty(cachedAfter);
    }

    private sealed class FakePriceProvider(Func<string, CancellationToken, Task<PriceResult>> handler) : IPriceProvider
    {
        public string SourceName => "steam_market";

        public async Task<IReadOnlyList<PriceResult>> GetPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
        {
            var list = new List<PriceResult>(marketHashNames.Count);
            foreach (var name in marketHashNames)
                list.Add(await handler(name, ct));
            return list;
        }
    }

    private sealed class GatedPriceRepository(
        IPriceRepository inner,
        TaskCompletionSource entered,
        TaskCompletionSource gate) : IPriceRepository
    {
        public Task<Price?> GetPriceAsync(string marketHashName, CancellationToken ct = default)
            => inner.GetPriceAsync(marketHashName, ct);

        public async Task<IReadOnlyList<Price>> GetPricesByNamesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
        {
            entered.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return await inner.GetPricesByNamesAsync(marketHashNames, ct);
        }

        public Task UpsertPriceAsync(Price price, CancellationToken ct = default) => inner.UpsertPriceAsync(price, ct);
        public Task UpsertPricesAsync(IReadOnlyList<Price> prices, CancellationToken ct = default) => inner.UpsertPricesAsync(prices, ct);
    }

    private sealed class FakeCacheManagementService : ICacheManagementService
    {
        public event Action<CacheScope>? CacheCleared;
        public void RaiseCleared(CacheScope scope) => CacheCleared?.Invoke(scope);
        public Task<CacheStatsDto> GetStatsAsync(CancellationToken ct = default)
            => Task.FromResult(new CacheStatsDto(new(0, 0), new(0, 0), new(0, 0)));
        public Task ClearAsync(CacheScope scope, CancellationToken ct = default)
        {
            CacheCleared?.Invoke(scope);
            return Task.CompletedTask;
        }
    }
}
