using System.Collections.Concurrent;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Domain.Games;
using SIV.UI.Services;
using SIV.UI.ViewModels;
using Xunit;

namespace SIV.Tests.UI;

public class LazyPricingViewModelTests
{
    [Fact]
    public void InventoryItemAndGroupViewModel_PriceStateTransitions_UpdateDisplayAndSpinner()
    {
        var item = new InventoryItemViewModel(new InventoryItem
        {
            Id = 1,
            Name = "AK-47 | Redline",
            BaseName = "AK-47",
            MarketHashName = "AK-47 | Redline (Field-Tested)",
            CanFetchMarketPrice = true
        });
        var group = new InventoryGroupViewModel([item]);

        // Initial unpriced state
        Assert.False(item.HasPrice);
        Assert.False(item.ShowPriceSpinner);
        Assert.False(group.ShowPriceSpinner);

        // Loading state
        item.IsPriceLoading = true;
        group.IsPriceLoading = true;
        Assert.True(item.ShowPriceSpinner);
        Assert.True(group.ShowPriceSpinner);

        // Unavailable state clears spinner
        item.IsPriceLoading = false;
        item.IsPriceUnavailable = true;
        group.UpdatePrice(null, DateTime.UtcNow, isUnavailable: true);
        Assert.False(item.ShowPriceSpinner);
        Assert.True(item.IsPriceUnavailable);
        Assert.NotEmpty(item.PriceStatusText);
        Assert.True(group.IsPriceUnavailable);
        Assert.False(group.ShowPriceSpinner);

        // Priced state overrides unavailable and formats values
        var ts = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        item.PriceUsd = 21.50m;
        item.IsPriceUnavailable = false;
        item.PriceUpdatedAt = ts;
        group.UpdatePrice(21.50m, ts, isUnavailable: false);

        Assert.True(item.HasPrice);
        Assert.False(item.ShowPriceSpinner);
        Assert.Equal("$21.50", item.PriceDisplayText);
        Assert.Equal("$21.50", item.PriceStatusText);
        Assert.Equal("$21.50", group.UnitPriceDisplay);
        Assert.Equal("$21.50", group.TotalPriceDisplay);
        Assert.False(group.IsPriceUnavailable);
    }

    [Fact]
    public async Task InventoryViewModel_ViewportHoverRateLimitAndDispose_WireScopesCleanly()
    {
        var pricing = new SpyPricingService();
        var nav = new NavigationService();
        var gc = new StubGCFactory();
        var settings = new FakeSettings();

        var vm = new InventoryViewModel(gc, pricing, nav, settings, 730, autoLoadOnActivate: false);

        // Viewport update pushes Visible and Prefetch (excluding visible items from prefetch)
        vm.UpdateVisibleMarketNames(["Item A", "Item B"], ["Item B", "Item C"]);
        Assert.True(pricing.Scopes.TryGetValue("inventory:visible", out var vis));
        Assert.Equal(MarketPricePriority.Visible, vis.Priority);
        Assert.Equal(2, vis.Names.Count);
        Assert.Contains("Item A", vis.Names);
        Assert.Contains("Item B", vis.Names);

        Assert.True(pricing.Scopes.TryGetValue("inventory:prefetch", out var pre));
        Assert.Equal(MarketPricePriority.Prefetch, pre.Priority);
        Assert.Single(pre.Names);
        Assert.Contains("Item C", pre.Names);

        // Hover cancel before 120ms dwell fires ZERO requests
        var hoverItem = new InventoryItemViewModel(new InventoryItem
        {
            Id = 10,
            Name = "Hover Skin",
            MarketHashName = "Hover Skin",
            CanFetchMarketPrice = true
        });
        vm.RequestHoverPrice(hoverItem);
        vm.CancelHoverPrice();
        await Task.Delay(180);
        Assert.Empty(pricing.PriorityRequests);

        // Hover allowed past 120ms dwell fires Immediate request
        vm.RequestHoverPrice(hoverItem);
        await WaitUntilAsync(() => pricing.PriorityRequests.Any(r => r.Name == "Hover Skin" && r.Priority == MarketPricePriority.Immediate));
        Assert.Contains(pricing.PriorityRequests, r => r.Name == "Hover Skin" && r.Priority == MarketPricePriority.Immediate);

        // Rate limit state updates banner (allow async dispatch on loaded CI runners)
        pricing.EmitRateLimit(new RateLimitStatus(true, DateTime.UtcNow.AddSeconds(45), 1, 5000, "Paused"));
        await WaitUntilAsync(() => vm.IsRateLimited && vm.RateLimitBannerMessage.Contains("rate limit", StringComparison.OrdinalIgnoreCase));
        Assert.True(vm.IsRateLimited);
        Assert.Contains("rate limit", vm.RateLimitBannerMessage, StringComparison.OrdinalIgnoreCase);

        pricing.EmitRateLimit(new RateLimitStatus(false, null, 0, 2500, null));
        await WaitUntilAsync(() => !vm.IsRateLimited && string.IsNullOrEmpty(vm.RateLimitBannerMessage));
        Assert.False(vm.IsRateLimited);
        Assert.Equal(string.Empty, vm.RateLimitBannerMessage);

        // Dispose cancels viewport scopes and unsubscribes all events
        vm.Dispose();
        Assert.Contains("inventory:visible", pricing.CancelledScopes);
        Assert.Contains("inventory:prefetch", pricing.CancelledScopes);
        Assert.Equal(0, pricing.ProgressSubscriberCount);
        Assert.Equal(0, pricing.PriceFetchedSubscriberCount);
        Assert.Equal(0, pricing.RateLimitSubscriberCount);
    }

    [Fact]
    public async Task CasketDetailViewModel_ScopesLivePriceEventsRateLimitAndDispose()
    {
        var pricing = new SpyPricingService();
        var nav = new NavigationService();
        var settings = new FakeSettings { UseBulkPriceFeed = false };

        var contents = new List<InventoryItem>
        {
            new() { Id = 1, Name = "Case X", BaseName = "Case X", MarketHashName = "Case X", GroupKey = "g1", CanFetchMarketPrice = true },
            new() { Id = 2, Name = "Case X", BaseName = "Case X", MarketHashName = "Case X", GroupKey = "g1", CanFetchMarketPrice = true },
            new() { Id = 3, Name = "Unlisted Sticker", BaseName = "Sticker", MarketHashName = "Unlisted Sticker", GroupKey = "g2", CanFetchMarketPrice = true }
        };

        var totals = new ConcurrentQueue<decimal>();
        var vm = new CasketDetailViewModel(
            "Vault 1",
            null,
            contents,
            nav,
            pricingService: pricing,
            settingsService: settings,
            appId: 730,
            casketId: 4242);
        vm.OnTotalPriceChanged = t => totals.Enqueue(t);

        // Viewport scope uses unique casket:{id} prefix
        vm.UpdateVisibleMarketNames(["Case X"], ["Unlisted Sticker"]);
        Assert.True(pricing.Scopes.ContainsKey("casket:4242:visible"));
        Assert.True(pricing.Scopes.ContainsKey("casket:4242:prefetch"));

        // Live OnPriceFetched updates both items & groups and triggers coalesced OnTotalPriceChanged (150ms)
        pricing.EmitPriceFetched(new PriceResult("Case X", 3.50m, "steam_market", DateTime.UtcNow));
        pricing.EmitPriceFetched(new PriceResult("Unlisted Sticker", null, "steam_market", DateTime.UtcNow, IsUnavailable: true));
        await WaitUntilAsync(() =>
            vm.Groups.First(g => g.MarketHashName == "Case X").TotalPriceUsd == 7.00m
            && vm.Groups.First(g => g.MarketHashName == "Unlisted Sticker").IsPriceUnavailable
            && totals.Contains(7.00m));

        Assert.Equal(3.50m, vm.Groups.First(g => g.MarketHashName == "Case X").UnitPriceUsd);
        Assert.Equal(7.00m, vm.Groups.First(g => g.MarketHashName == "Case X").TotalPriceUsd);
        Assert.True(vm.Groups.First(g => g.MarketHashName == "Unlisted Sticker").IsPriceUnavailable);
        Assert.Contains(7.00m, totals);

        // Rate limit banner updates
        pricing.EmitRateLimit(new RateLimitStatus(true, DateTime.UtcNow.AddSeconds(30), 1, 5000, "Cooling down"));
        await WaitUntilAsync(() => vm.IsRateLimited);
        Assert.True(vm.IsRateLimited);

        // Dispose cancels casket scopes and unsubscribes events
        vm.Dispose();
        Assert.Contains("casket:4242:visible", pricing.CancelledScopes);
        Assert.Contains("casket:4242:prefetch", pricing.CancelledScopes);
        Assert.Equal(0, pricing.PriceFetchedSubscriberCount);
        Assert.Equal(0, pricing.RateLimitSubscriberCount);
    }

    [Fact]
    public async Task CasketDetailViewModel_FetchPrices_RefreshesBulkPricesAndFormatsPercentProgress()
    {
        var pricing = new SpyPricingService
        {
            CachedPrices = new Dictionary<string, PriceResult>(StringComparer.OrdinalIgnoreCase)
            {
                ["Sticker A"] = new("Sticker A", 1.10m, "csgotrader_steam", DateTime.UtcNow, FromCache: true),
                ["Sticker B"] = new("Sticker B", 2.20m, "csgotrader_steam", DateTime.UtcNow, FromCache: true)
            }
        };
        var nav = new NavigationService();
        var settings = new FakeSettings { UseBulkPriceFeed = false };
        var contents = new List<InventoryItem>
        {
            new() { Id = 1, Name = "Sticker A", BaseName = "Sticker", MarketHashName = "Sticker A", GroupKey = "g1", CanFetchMarketPrice = true },
            new() { Id = 2, Name = "Sticker B", BaseName = "Sticker", MarketHashName = "Sticker B", GroupKey = "g2", CanFetchMarketPrice = true }
        };

        using var vm = new CasketDetailViewModel(
            "Sticker Vault", null, contents, nav,
            pricingService: pricing, settingsService: settings, appId: 730, casketId: 9001);

        await vm.FetchPricesCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.PricingTotal);
        Assert.Equal(2, vm.PricingCompleted);
        Assert.Equal(100, vm.PricingPercent);
        Assert.Equal("Fetching prices: 2 / 2 (100%)", vm.PricingStatusText);
        Assert.Equal("2 / 2 (100%)", vm.PricingCompactStatusText);
        Assert.Equal(2, pricing.PriorityRequests.Count);
        Assert.All(pricing.PriorityRequests, r => Assert.True(r.ForceRefresh));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    private sealed class SpyPricingService : IPricingService
    {
        private Action<PriceFetchProgress>? _onProgress;
        private Action<PriceResult>? _onPriceFetched;
        private Action<RateLimitStatus>? _onRateLimit;

        public ConcurrentDictionary<string, (HashSet<string> Names, MarketPricePriority Priority)> Scopes { get; } = new();
        public ConcurrentQueue<string> CancelledScopes { get; } = new();
        public ConcurrentQueue<(string Name, MarketPricePriority Priority, bool ForceRefresh)> PriorityRequests { get; } = new();

        public RateLimitStatus CurrentRateLimitStatus { get; private set; } = new(false, null, 0, 2500, null);
        public int ProgressSubscriberCount => _onProgress?.GetInvocationList().Length ?? 0;
        public int PriceFetchedSubscriberCount => _onPriceFetched?.GetInvocationList().Length ?? 0;
        public int RateLimitSubscriberCount => _onRateLimit?.GetInvocationList().Length ?? 0;

        public event Action<PriceFetchProgress>? OnProgressChanged
        {
            add => _onProgress += value;
            remove => _onProgress -= value;
        }

        public event Action<PriceResult>? OnPriceFetched
        {
            add => _onPriceFetched += value;
            remove => _onPriceFetched -= value;
        }

        public event Action<RateLimitStatus>? OnRateLimitStateChanged
        {
            add => _onRateLimit += value;
            remove => _onRateLimit -= value;
        }

        public void EmitPriceFetched(PriceResult result) => _onPriceFetched?.Invoke(result);

        public void EmitRateLimit(RateLimitStatus status)
        {
            CurrentRateLimitStatus = status;
            _onRateLimit?.Invoke(status);
        }

        public Task StartPriceFetchAsync(uint appId, IReadOnlyList<string> marketHashNames, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PriceResult?> FetchSinglePriceAsync(string marketHashName, bool forceRefresh = false, CancellationToken ct = default) => Task.FromResult<PriceResult?>(null);
        public Task<PriceFetchProgress> GetProgressAsync(CancellationToken ct = default) => Task.FromResult(new PriceFetchProgress(0, 0, 0, SessionStatus.Completed, null));
        public Task<PriceSummaryDto> GetSummaryAsync(IReadOnlyList<InventoryGroupDto> groups, CancellationToken ct = default) => Task.FromResult(new PriceSummaryDto(0, 0, 0, 0, null, groups));
        public Task<IReadOnlyList<PriceResult>> LoadCachedPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PriceResult>>([]);

        public Dictionary<string, PriceResult> CachedPrices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(
            IEnumerable<string> marketHashNames, int appId = 730, bool includeStale = true, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, PriceResult>>(CachedPrices);

        public void UpdateScope(string scopeId, IReadOnlyCollection<string> marketHashNames, MarketPricePriority priority, int appId = 730)
            => Scopes[scopeId] = (new HashSet<string>(marketHashNames, StringComparer.OrdinalIgnoreCase), priority);

        public void CancelScope(string scopeId)
        {
            Scopes.TryRemove(scopeId, out _);
            CancelledScopes.Enqueue(scopeId);
        }

        public Task<PriceResult?> RequestPriorityPriceAsync(
            string marketHashName, MarketPricePriority priority, int appId = 730, bool forceRefresh = false, CancellationToken ct = default)
        {
            PriorityRequests.Enqueue((marketHashName, priority, forceRefresh));
            return Task.FromResult<PriceResult?>(new PriceResult(marketHashName, 1.23m, "steam_market", DateTime.UtcNow));
        }

        public Task<int> EnsureBulkPricesLoadedAsync(
            int appId = 730, IEnumerable<string>? targetMarketHashNames = null, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class StubGCFactory : IGCServiceFactory
    {
        public IGCService Create(IGameDefinition game) => throw new NotSupportedException();
        public IReadOnlyList<IGameDefinition> SupportedGames => [];
        public IItemDefinitionProvider? GetItemDefinitionProvider(uint appId) => null;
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
