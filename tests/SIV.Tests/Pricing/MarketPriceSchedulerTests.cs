using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Infrastructure.Persistence;
using SIV.Infrastructure.Pricing;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Xunit;

namespace SIV.Tests.Pricing;

public class MarketPriceSchedulerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly PriceRepository _repo;
    private readonly string _tempDir;

    public MarketPriceSchedulerTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<SivDbContext>()
            .UseSqlite(_connection)
            .Options;

        var factory = new TestDbContextFactory(options);
        using var db = factory.CreateDbContext();
        SivDbContext.ConfigureDatabase(db);

        _repo = new PriceRepository(factory);
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-sched-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        _connection.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task RequestPriorityPriceAsync_DeduplicatesConcurrentRequestsAndPromotesPriority()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchedOrder = new ConcurrentQueue<string>();
        var callCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var provider = new FakePriceProvider(async (name, ct) =>
        {
            fetchedOrder.Enqueue(name);
            callCounts.AddOrUpdate(name, 1, (_, c) => c + 1);
            if (name == "Blocker")
                await gate.Task.WaitAsync(ct);

            return new PriceResult(name, 12.34m, "steam_market", DateTime.UtcNow);
        });

        var settings = new FakeSettings { PriceMaxConcurrency = 1, UseBulkPriceFeed = false };
        using var scheduler = new MarketPriceScheduler(_repo, provider, settings, NullLogger.Instance);

        // Start a blocking item so the single worker is busy while we enqueue prioritized items
        var blockerTask = scheduler.RequestPriorityPriceAsync("Blocker", MarketPricePriority.Immediate);
        while (!fetchedOrder.Contains("Blocker"))
            await Task.Delay(5);

        // Enqueue Background item first, then Visible item, then Immediate item + duplicate Immediate request
        var bgTask = scheduler.RequestPriorityPriceAsync("BgItem", MarketPricePriority.Background);
        var visTask = scheduler.RequestPriorityPriceAsync("VisItem", MarketPricePriority.Visible);
        var immTask1 = scheduler.RequestPriorityPriceAsync("ImmItem", MarketPricePriority.Immediate);
        var immTask2 = scheduler.RequestPriorityPriceAsync("ImmItem", MarketPricePriority.Immediate);

        gate.SetResult();

        var results = await Task.WhenAll(blockerTask, bgTask, visTask, immTask1, immTask2);
        Assert.All(results, r => Assert.Equal(12.34m, r?.PriceUSD));
        Assert.Equal(1, callCounts["ImmItem"]);

        var order = fetchedOrder.ToArray();
        Assert.Equal(["Blocker", "ImmItem", "VisItem", "BgItem"], order);
    }

    [Fact]
    public async Task CancelScope_DropsUnstartedItemsAndDoesNotOrphanDemotedItems()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetched = new ConcurrentBag<string>();

        var provider = new FakePriceProvider(async (name, ct) =>
        {
            fetched.Add(name);
            if (name == "Blocker")
                await gate.Task.WaitAsync(ct);

            return new PriceResult(name, 5.00m, "steam_market", DateTime.UtcNow);
        });

        var settings = new FakeSettings { PriceMaxConcurrency = 1, UseBulkPriceFeed = false };
        using var scheduler = new MarketPriceScheduler(_repo, provider, settings, NullLogger.Instance);

        var blockerTask = scheduler.RequestPriorityPriceAsync("Blocker", MarketPricePriority.Immediate);
        while (!fetched.Contains("Blocker"))
            await Task.Delay(5);

        // "DropMe" is only in visible scope -> cancelling visible should drop it completely
        // "DemoteMe" is in visible scope first, then also requested at Background -> cancelling visible demotes it to Background and MUST still complete!
        scheduler.UpdateScope("visible", ["DropMe", "DemoteMe"], MarketPricePriority.Visible);
        var demoteWaiter = scheduler.RequestPriorityPriceAsync("DemoteMe", MarketPricePriority.Background);
        scheduler.CancelScope("visible");

        gate.SetResult();

        await blockerTask;
        var demotedResult = await demoteWaiter.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(demotedResult);
        Assert.Equal(5.00m, demotedResult.PriceUSD);
        Assert.DoesNotContain("DropMe", fetched);
        Assert.Contains("DemoteMe", fetched);
    }

    [Fact]
    public async Task NegativeCacheAndStaleWhileRevalidate_RespectTtlPolicies()
    {
        var now = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        var providerCalls = 0;

        var provider = new FakePriceProvider((name, _) =>
        {
            Interlocked.Increment(ref providerCalls);
            return Task.FromResult(name == "Unlisted"
                ? new PriceResult(name, null, "steam_market", now, IsUnavailable: true)
                : new PriceResult(name, 20.00m, "steam_market", now, IsUnavailable: false));
        });

        var settings = new FakeSettings { PriceCacheDurationHours = 6, UseBulkPriceFeed = false };
        using var scheduler = new MarketPriceScheduler(_repo, provider, settings, NullLogger.Instance, utcNow: () => now);

        // Fetch unlisted -> negative cached for 12h
        var unlisted1 = await scheduler.RequestPriorityPriceAsync("Unlisted", MarketPricePriority.Immediate);
        Assert.True(unlisted1?.IsUnavailable);
        Assert.Equal(1, providerCalls);

        // 2 hours later -> served from negative cache, zero HTTP calls
        now = now.AddHours(2);
        var unlisted2 = await scheduler.RequestPriorityPriceAsync("Unlisted", MarketPricePriority.Immediate);
        Assert.True(unlisted2?.IsUnavailable);
        Assert.Equal(1, providerCalls);

        // Fetch normal item -> fresh within 6h, stale after 7h (within 7d StaleTTL)
        var priced = await scheduler.RequestPriorityPriceAsync("AK-47", MarketPricePriority.Immediate);
        Assert.Equal(20.00m, priced?.PriceUSD);
        await scheduler.FlushPendingWritesAsync();

        // Advance 7 hours -> stale!
        now = now.AddHours(7);
        var withStale = await scheduler.GetCachedPricesAsync(["AK-47"], includeStale: true);
        Assert.True(withStale.TryGetValue("AK-47", out var staleResult));
        Assert.True(staleResult.IsStale);
        Assert.Equal(20.00m, staleResult.PriceUSD);

        var freshOnly = await scheduler.GetCachedPricesAsync(["AK-47"], includeStale: false);
        Assert.DoesNotContain("AK-47", freshOnly.Keys);
    }

    [Fact]
    public async Task Http429_RequeuesWithoutCountingAsFailureAndResolvesOnRetry()
    {
        var attempts = 0;
        var provider = new FakePriceProvider((name, _) =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt <= 2)
                throw new HttpRequestException("Rate limited", null, HttpStatusCode.TooManyRequests);

            return Task.FromResult(new PriceResult(name, 9.50m, "steam_market", DateTime.UtcNow));
        });

        // Even with PriceMaxConsecutiveFailures = 1, 429s must NOT count as failures!
        var settings = new FakeSettings { PriceMaxConsecutiveFailures = 1, UseBulkPriceFeed = false };
        using var scheduler = new MarketPriceScheduler(_repo, provider, settings, NullLogger.Instance);

        var result = await scheduler.RequestPriorityPriceAsync("Case X", MarketPricePriority.Immediate)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(result);
        Assert.Equal(9.50m, result.PriceUSD);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task EnsureBulkPricesLoadedAsync_PopulatesMissingWithoutOverwritingFreshSteamPrice()
    {
        var now = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        await _repo.UpsertPriceAsync(new Price
        {
            MarketHashName = "Fresh Steam Item",
            PriceUSD = 50.00m,
            Source = "steam_market",
            RequestUrl = "https://steamcommunity.com/...",
            UpdatedAt = now.AddHours(-1),
            IsUnavailable = false
        });

        var bulkHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"Fresh Steam Item":{"last_24h":40.00},"Missing Item":{"last_24h":3.25}}""",
                Encoding.UTF8,
                "application/json")
        });
        using var http = new HttpClient(bulkHandler);
        using var bulkFeed = new CsgoTraderPriceFeed(_tempDir, http, NullLogger<CsgoTraderPriceFeed>.Instance, () => now);

        var provider = new FakePriceProvider((_, _) => throw new InvalidOperationException("Should not hit live Steam"));
        var settings = new FakeSettings { PriceCacheDurationHours = 12, UseBulkPriceFeed = true };
        using var scheduler = new MarketPriceScheduler(_repo, provider, settings, NullLogger.Instance, bulkFeed, () => now);

        var applied = await scheduler.EnsureBulkPricesLoadedAsync(730, ["Fresh Steam Item", "Missing Item"]);
        await scheduler.FlushPendingWritesAsync();

        Assert.Equal(1, applied);

        var cached = await scheduler.GetCachedPricesAsync(["Fresh Steam Item", "Missing Item"]);
        Assert.Equal(50.00m, cached["Fresh Steam Item"].PriceUSD);
        Assert.Equal("steam_market", cached["Fresh Steam Item"].Source);
        Assert.Equal(3.25m, cached["Missing Item"].PriceUSD);
        Assert.Equal(CsgoTraderPriceFeed.SourceName, cached["Missing Item"].Source);
    }

    [Fact]
    public async Task PricingService_GetSummaryAsync_UsesSingleBatchedQueryAndExcludesUnavailable()
    {
        var countingRepo = new CountingPriceRepository(_repo);
        var now = DateTime.UtcNow;
        await _repo.UpsertPricesAsync([
            new Price { MarketHashName = "Item A", PriceUSD = 10m, Source = "steam_market", UpdatedAt = now },
            new Price { MarketHashName = "Item B", PriceUSD = 0m, Source = "steam_market", UpdatedAt = now, IsUnavailable = true }
        ]);

        var limiter = new AdaptiveRateLimiter(2000, 2000, 30000, delayAsync: (_, _) => Task.CompletedTask);
        var provider = new FakePriceProvider((_, _) => Task.FromResult(new PriceResult("", null, null)));
        using var svc = new PricingService(countingRepo, provider, limiter, new FakeSettings(), NullLogger<PricingService>.Instance);

        var groups = new List<InventoryGroupDto>
        {
            new("Item A", 3, null, null),
            new("Item B", 2, null, null),
            new("Item C", 1, null, null)
        };

        var summary = await svc.GetSummaryAsync(groups);

        Assert.Equal(1, countingRepo.BatchQueryCount);
        Assert.Equal(0, countingRepo.SingleQueryCount);
        Assert.Equal(30m, summary.TotalValue);
        Assert.Equal(6, summary.TotalItemCount);
        Assert.Equal(3, summary.ItemsWithPrice);
        Assert.Equal(3, summary.ItemsWithoutPrice);
    }

    private sealed class TestDbContextFactory(DbContextOptions<SivDbContext> options) : IDbContextFactory<SivDbContext>
    {
        public SivDbContext CreateDbContext() => new(options);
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

    private sealed class CountingPriceRepository(IPriceRepository inner) : IPriceRepository
    {
        public int SingleQueryCount { get; private set; }
        public int BatchQueryCount { get; private set; }

        public Task<Price?> GetPriceAsync(string marketHashName, CancellationToken ct = default)
        {
            SingleQueryCount++;
            return inner.GetPriceAsync(marketHashName, ct);
        }

        public Task<IReadOnlyList<Price>> GetPricesByNamesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
        {
            BatchQueryCount++;
            return inner.GetPricesByNamesAsync(marketHashNames, ct);
        }

        public Task UpsertPriceAsync(Price price, CancellationToken ct = default) => inner.UpsertPriceAsync(price, ct);
        public Task UpsertPricesAsync(IReadOnlyList<Price> prices, CancellationToken ct = default) => inner.UpsertPricesAsync(prices, ct);
        public Task<PriceFetchSession?> GetActiveSessionAsync(CancellationToken ct = default) => inner.GetActiveSessionAsync(ct);
        public Task<PriceFetchSession> CreateSessionAsync(PriceFetchSession session, CancellationToken ct = default) => inner.CreateSessionAsync(session, ct);
        public Task UpdateSessionAsync(PriceFetchSession session, CancellationToken ct = default) => inner.UpdateSessionAsync(session, ct);
        public Task AddQueueItemsAsync(IEnumerable<PriceFetchQueueItem> items, CancellationToken ct = default) => inner.AddQueueItemsAsync(items, ct);
        public Task<IReadOnlyList<PriceFetchQueueItem>> GetPendingQueueItemsAsync(int sessionId, int batchSize, CancellationToken ct = default) => inner.GetPendingQueueItemsAsync(sessionId, batchSize, ct);
        public Task UpdateQueueItemAsync(PriceFetchQueueItem item, CancellationToken ct = default) => inner.UpdateQueueItemAsync(item, ct);
        public Task<int> GetQueueCountByStatusAsync(int sessionId, FetchItemStatus status, CancellationToken ct = default) => inner.GetQueueCountByStatusAsync(sessionId, status, ct);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class FakeSettings : ISettingsService
    {
        public int PriceCacheDurationHours { get; set; } = 12;
        public int PriceRequestDelayMs { get; set; } = 2500;
        public int PriceMaxConcurrency { get; set; } = 1;
        public int PriceMaxConsecutiveFailures { get; set; } = 3;
        public int PriceRetryDelaySeconds { get; set; } = 10;
        public bool UseBulkPriceFeed { get; set; } = true;
        public AppTheme Theme { get; set; } = AppTheme.Dark;
        public bool EnableIconCache { get; set; } = true;
        public string UpdateRepoUrl { get; set; } = string.Empty;
        public OpenLinkIn OpenLinkIn { get; set; } = OpenLinkIn.Browser;
        public bool ShowUpdateButton { get; set; } = true;
        public Task SaveAsync() => Task.CompletedTask;
        public Task LoadAsync() => Task.CompletedTask;
    }
}
