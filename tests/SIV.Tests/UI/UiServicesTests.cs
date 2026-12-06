using System.Collections.Concurrent;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.UI.Services;
using SIV.UI.Utilities;
using SIV.UI.ViewModels;
using Xunit;

namespace SIV.Tests.UI;

public class UiServicesTests
{
    [Fact]
    public void SortState_SortChanged_FiresExactlyOncePerMutation()
    {
        var state = new SortState();
        var sortChangedCount = 0;
        state.SortChanged += () => sortChangedCount++;

        // Selecting a different option that changes BOTH Field and Direction (Newest Desc -> Name Asc)
        var nameOption = SortState.AllOptions.First(o => o.Field == SortField.Name);
        state.SelectedOption = nameOption;
        Assert.Equal(1, sortChangedCount);
        Assert.Equal(SortField.Name, state.Field);
        Assert.Equal(SortDirection.Ascending, state.Direction);

        // Re-selecting the same option fires 0 times
        state.SelectedOption = nameOption;
        Assert.Equal(1, sortChangedCount);

        // ToggleDirection fires once
        state.ToggleDirection();
        Assert.Equal(2, sortChangedCount);
        Assert.Equal(SortDirection.Descending, state.Direction);

        // Toggle same field flips direction and fires once
        state.Toggle(SortField.Name);
        Assert.Equal(3, sortChangedCount);
        Assert.Equal(SortDirection.Ascending, state.Direction);

        // Toggle different field changes Field + Direction + SelectedOption and fires once
        state.Toggle(SortField.Price);
        Assert.Equal(4, sortChangedCount);
        Assert.Equal(SortField.Price, state.Field);
        Assert.Equal(SortDirection.Descending, state.Direction);
        Assert.Equal(SortField.Price, state.SelectedOption.Field);
    }

    [Fact]
    public void SortHelper_TieBreakersAndFlatQuantitySort_AreDeterministic()
    {
        var items = new[]
        {
            CreateItem(id: 30, name: "AK-47 | Redline", groupKey: "g-ak", paintWear: 0.25f),
            CreateItem(id: 10, name: "AK-47 | Redline", groupKey: "g-ak", paintWear: 0.16f),
            CreateItem(id: 20, name: "AK-47 | Redline", groupKey: "g-ak", paintWear: 0.16f),
            CreateItem(id: 40, name: "Kilowatt Case", groupKey: "g-case", paintWear: 0f),
            CreateItem(id: 41, name: "Kilowatt Case", groupKey: "g-case", paintWear: 0f),
            CreateItem(id: 42, name: "Kilowatt Case", groupKey: "g-case", paintWear: 0f),
            CreateItem(id: 43, name: "Kilowatt Case", groupKey: "g-case", paintWear: 0f),
            CreateItem(id: 50, name: "AWP | Asiimov", groupKey: "g-awp", paintWear: 0.21f),
        };

        // Tie-breaker: Name -> PaintWear -> Id
        var byName = SortHelper.SortItems(items, new SortState { Field = SortField.Name, Direction = SortDirection.Ascending })
            .Where(i => i.Name == "AK-47 | Redline")
            .Select(i => i.Id)
            .ToList();
        Assert.Equal([10UL, 20UL, 30UL], byName);

        // Quantity sort on flat items orders by group frequency (4 cases, 3 AKs, 1 AWP)
        var byQtyDesc = SortHelper.SortItems(items, new SortState { Field = SortField.Quantity, Direction = SortDirection.Descending })
            .Select(i => i.Name)
            .ToList();
        Assert.Equal("Kilowatt Case", byQtyDesc[0]);
        Assert.Equal("Kilowatt Case", byQtyDesc[3]);
        Assert.Equal("AK-47 | Redline", byQtyDesc[4]);
        Assert.Equal("AK-47 | Redline", byQtyDesc[6]);
        Assert.Equal("AWP | Asiimov", byQtyDesc[7]);

        var byQtyAsc = SortHelper.SortItems(items, new SortState { Field = SortField.Quantity, Direction = SortDirection.Ascending })
            .Select(i => i.Name)
            .ToList();
        Assert.Equal("AWP | Asiimov", byQtyAsc[0]);
        Assert.Equal("Kilowatt Case", byQtyAsc[^1]);

        // Group tie-breaker: Name -> MarketHashName -> Count desc
        var g1 = new InventoryGroupViewModel([CreateItem(1, "AK-47 | Redline", mhn: "StatTrak™ AK-47 | Redline (FT)")]);
        var g2 = new InventoryGroupViewModel([CreateItem(2, "AK-47 | Redline", mhn: "AK-47 | Redline (FT)")]);
        var sortedGroups = SortHelper.SortGroups([g1, g2], new SortState { Field = SortField.Name, Direction = SortDirection.Ascending }).ToList();
        Assert.Equal("AK-47 | Redline (FT)", sortedGroups[0].MarketHashName);
        Assert.Equal("StatTrak™ AK-47 | Redline (FT)", sortedGroups[1].MarketHashName);
    }

    [Fact]
    public void CtsHelper_ReplaceCancelAndTryDisposeIfCurrent_AreRaceSafeAndIdempotent()
    {
        CancellationTokenSource? slot = null;

        var cts1 = CtsHelper.Replace(ref slot);
        Assert.Same(cts1, slot);
        Assert.False(cts1.IsCancellationRequested);

        // Replacing cancels and disposes cts1
        var cts2 = CtsHelper.Replace(ref slot);
        Assert.Same(cts2, slot);
        Assert.Throws<ObjectDisposedException>(() => _ = cts1.Token);

        // TryDisposeIfCurrent with stale cts1 leaves cts2 intact
        CtsHelper.TryDisposeIfCurrent(ref slot, cts1);
        Assert.Same(cts2, slot);
        Assert.False(cts2.IsCancellationRequested);

        // TryDisposeIfCurrent with current cts2 clears slot and disposes cts2
        CtsHelper.TryDisposeIfCurrent(ref slot, cts2);
        Assert.Null(slot);
        Assert.Throws<ObjectDisposedException>(() => _ = cts2.Token);

        // CancelAndDispose with linked parent token + idempotent repeated calls
        using var parent = new CancellationTokenSource();
        var linked = CtsHelper.Replace(ref slot, parent.Token);
        parent.Cancel();
        Assert.True(linked.IsCancellationRequested);

        CtsHelper.CancelAndDispose(ref slot);
        CtsHelper.CancelAndDispose(ref slot);
        Assert.Null(slot);
    }

    [Fact]
    public void UiThreadDispatcher_PostsWhenOffContextAndRunsInlineWhenOnContextOrImmediate()
    {
        var ranInline = false;
        UiThreadDispatcher.Immediate.Post(() => ranInline = true);
        Assert.True(ranInline);
        Assert.False(UiThreadDispatcher.Immediate.HasContext);

        var spyContext = new RecordingSynchronizationContext();
        var dispatcher = new UiThreadDispatcher(spyContext);
        Assert.True(dispatcher.HasContext);

        // Off-context: goes through SynchronizationContext.Post
        var executed = 0;
        dispatcher.Post(() => executed++);
        Assert.Equal(1, spyContext.PostCount);
        Assert.Equal(1, executed);

        // On-context: executes directly without posting
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(spyContext);
            dispatcher.Post(() => executed++);
            Assert.Equal(1, spyContext.PostCount);
            Assert.Equal(2, executed);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Theory]
    [InlineData(0.01f, ItemExterior.FactoryNew, "Factory New", "#4CAF50")]
    [InlineData(0.07f, ItemExterior.MinimalWear, "Minimal Wear", "#8BC34A")]
    [InlineData(0.15f, ItemExterior.FieldTested, "Field-Tested", "#FFC107")]
    [InlineData(0.38f, ItemExterior.WellWorn, "Well-Worn", "#FF9800")]
    [InlineData(0.45f, ItemExterior.BattleScarred, "Battle-Scarred", "#F44336")]
    public void ExteriorHelper_MapsWearToExteriorDisplayAndColor(
        float wear, ItemExterior expectedExterior, string expectedName, string expectedColor)
    {
        Assert.Equal(expectedExterior, ExteriorHelper.FromWear(wear));
        Assert.Equal(expectedName, ExteriorHelper.GetDisplayName(wear));
        Assert.Equal(expectedColor, ExteriorHelper.GetColor(wear));
    }

    [Fact]
    public void AppVersionHelper_HandlesNullAssemblyAndStripsMetadata()
    {
        Assert.Equal("0.0.0", AppVersionHelper.GetVersion(null));
        var selfVersion = AppVersionHelper.GetVersion(typeof(AppVersionHelper).Assembly);
        Assert.False(string.IsNullOrWhiteSpace(selfVersion));
        Assert.DoesNotContain('+', selfVersion);
    }

    [Fact]
    public void InventoryItemViewModelFactory_BuildsIconMapResolvesOriginsAndPopulatesStickers()
    {
        var items = new[]
        {
            new InventoryItem { Id = 1, DefIndex = 100, IconUrl = "hash-100" },
            new InventoryItem { Id = 2, DefIndex = 100, IconUrl = "hash-duplicate" },
            new InventoryItem { Id = 3, DefIndex = 200, IconUrl = "" }
        };

        var map = InventoryItemViewModelFactory.BuildIconMap(items);
        Assert.Single(map);
        Assert.Equal("hash-100", map[100]);

        var provider = new StubItemDefinitionProvider();
        var origins = new List<ItemOriginInfo>
        {
            new() { Name = "FromMap", DefIndex = 100, IconUrl = "" },
            new() { Name = "FromHash", DefIndex = 0, IconUrl = "" },
            new() { Name = "FromDef", DefIndex = 555, IconUrl = "" }
        };

        Assert.True(InventoryItemViewModelFactory.ResolveOriginIcons(origins, map, provider));
        Assert.Equal("hash-100", origins[0].IconUrl);
        Assert.Equal("resolved-hash", origins[1].IconUrl);
        Assert.Equal("def-555-icon", origins[2].IconUrl);
        // Second call makes no changes
        Assert.False(InventoryItemViewModelFactory.ResolveOriginIcons(origins, map, provider));

        var weapon = new InventoryItem
        {
            Id = 9,
            DefIndex = 7,
            Name = "AK-47",
            Stickers = [new InventorySticker { StickerId = 42, Name = "Katowice", Wear = 0.1f }],
            Keychain = new InventoryKeychain { KeychainId = 77, Name = "Lil' Ava" }
        };
        var vm = new InventoryItemViewModel(weapon);
        InventoryItemViewModelFactory.PopulateStickerCards(vm, weapon, provider);
        Assert.Equal(2, vm.StickerCards.Count);
        Assert.False(vm.StickerCards[0].IsKeychain);
        Assert.Equal("sticker-42", vm.StickerCards[0].IconUrl);
        Assert.True(vm.StickerCards[1].IsKeychain);
        Assert.Equal("keychain-77", vm.StickerCards[1].IconUrl);
    }

    [Fact]
    public void PriceIndexStore_RebuildsPropagatesAndTogglesLoadingState()
    {
        var item1 = CreateItem(1, "Case A", mhn: "Case A", canFetchPrice: true);
        var item2 = CreateItem(2, "Case A", mhn: "case a", canFetchPrice: true);
        var nonFetchable = CreateItem(3, "Stock Knife", mhn: "Stock Knife", canFetchPrice: false);
        var group = new InventoryGroupViewModel([item1, item2]);

        var store = new PriceIndexStore();
        store.Rebuild([item1, item2, nonFetchable], [group]);

        Assert.Equal(2, store.IndexedItemNameCount);
        Assert.Equal(1, store.IndexedGroupNameCount);

        var fetchable = PriceIndexStore.GetFetchableMarketNames([item1, item2, nonFetchable]);
        Assert.Single(fetchable);
        Assert.Equal("Case A", fetchable[0]);

        // SetLoadingState ignores non-fetchable
        store.SetLoadingState("Case A", isLoading: true, onlyIfUnpriced: true);
        store.SetLoadingState("Stock Knife", isLoading: true, onlyIfUnpriced: true);
        Assert.True(item1.IsPriceLoading);
        Assert.True(item2.IsPriceLoading);
        Assert.True(group.IsPriceLoading);
        Assert.False(nonFetchable.IsPriceLoading);

        // Priced result updates all matching items + groups and clears spinner
        var now = DateTime.UtcNow;
        Assert.True(store.PropagatePriceResult(new PriceResult("CASE A", 4.25m, "steam_market", now)));
        Assert.Equal(4.25m, item1.PriceUsd);
        Assert.Equal(4.25m, item2.PriceUsd);
        Assert.Equal(8.50m, group.TotalPriceUsd);
        Assert.False(item1.IsPriceLoading);
        Assert.False(group.IsPriceLoading);

        // onlyIfUnpriced does not re-enable spinner once priced
        store.SetLoadingState("Case A", isLoading: true, onlyIfUnpriced: true);
        Assert.False(item1.IsPriceLoading);
        Assert.False(group.IsPriceLoading);

        // Unavailable result does not clobber existing price
        Assert.False(store.PropagatePriceResult(new PriceResult("Case A", null, "steam_market", now, IsUnavailable: true)));
        Assert.Equal(4.25m, item1.PriceUsd);
        Assert.False(item1.IsPriceUnavailable);
    }

    [Fact]
    public async Task ViewportPricingCoordinator_ManagesScopesLoadingIndicatorsAndHoverDwell()
    {
        var pricing = new StubPricingService();
        var itemA = CreateItem(1, "Skin A", mhn: "Skin A", canFetchPrice: true);
        var itemB = CreateItem(2, "Skin B", mhn: "Skin B", canFetchPrice: true);
        var itemC = CreateItem(3, "Skin C", mhn: "Skin C", canFetchPrice: true);

        var store = new PriceIndexStore();
        store.Rebuild([itemA, itemB, itemC], []);

        var resolvedHover = new ConcurrentQueue<PriceResult>();
        using var coordinator = new ViewportPricingCoordinator(
            pricing,
            store,
            visibleScopeId: "test:visible",
            prefetchScopeId: "test:prefetch",
            getAppId: () => 730,
            onHoverPriceResolved: r => resolvedHover.Enqueue(r),
            hoverDwellMs: 100);

        coordinator.UpdateVisibleMarketNames(["Skin A", "Skin B"], ["Skin B", "Skin C"]);
        Assert.True(itemA.IsPriceLoading);
        Assert.True(itemB.IsPriceLoading);
        Assert.False(itemC.IsPriceLoading);
        Assert.Equal(2, pricing.Scopes["test:visible"].Names.Count);
        Assert.Single(pricing.Scopes["test:prefetch"].Names);
        Assert.Contains("Skin C", pricing.Scopes["test:prefetch"].Names);

        // Scrolling Skin A out clears its loading indicator
        coordinator.UpdateVisibleMarketNames(["Skin B"], []);
        Assert.False(itemA.IsPriceLoading);
        Assert.True(itemB.IsPriceLoading);
        Assert.Contains("test:prefetch", pricing.CancelledScopes);

        // Cancelled hover before dwell fires zero requests
        coordinator.RequestHoverPrice(itemC);
        coordinator.CancelHoverPrice();
        await Task.Delay(150);
        Assert.Empty(pricing.PriorityRequests);

        // Hover past dwell fires Immediate request and invokes callback
        coordinator.RequestHoverPrice(itemC);
        await WaitUntilAsync(() => !resolvedHover.IsEmpty);
        Assert.Contains(pricing.PriorityRequests, r => r.Name == "Skin C" && r.Priority == MarketPricePriority.Immediate);
        Assert.True(resolvedHover.TryDequeue(out var result));
        Assert.Equal("Skin C", result.MarketHashName);

        // Dispose cancels scopes and clears remaining indicators
        coordinator.Dispose();
        Assert.False(itemB.IsPriceLoading);
        Assert.Contains("test:visible", pricing.CancelledScopes);
    }

    [Fact]
    public async Task RateLimitMonitor_TicksCountdownAndAutoClearsOnExpiryAndDispose()
    {
        var pricing = new StubPricingService();
        var baseTime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var clockTicks = baseTime.Ticks;
        var events = new ConcurrentQueue<(bool IsLimited, string Message)>();

        var monitor = new RateLimitMonitor(
            pricing,
            UiThreadDispatcher.Immediate,
            (isLimited, msg) => events.Enqueue((isLimited, msg)),
            utcNow: () => new DateTime(Interlocked.Read(ref clockTicks), DateTimeKind.Utc),
            tickInterval: TimeSpan.FromMilliseconds(20),
            runCountdownWithoutContext: true);

        // Initial non-rate-limited notification
        Assert.True(events.TryDequeue(out var initial));
        Assert.False(initial.IsLimited);
        Assert.Equal(string.Empty, initial.Message);

        // Trigger a 2-second cooldown
        pricing.EmitRateLimit(new RateLimitStatus(true, baseTime.AddSeconds(2), 1, 5000, "Paused"));
        await WaitUntilAsync(() => !events.IsEmpty);
        Assert.True(events.TryDequeue(out var firstLimited));
        Assert.True(firstLimited.IsLimited);
        Assert.Contains("2s", firstLimited.Message);

        // Advance clock by 1s and wait for countdown tick
        Interlocked.Exchange(ref clockTicks, baseTime.AddSeconds(1).Ticks);
        await WaitUntilAsync(() => events.Any(e => e.IsLimited && e.Message.Contains("1s")));
        Assert.Contains(events, e => e.IsLimited && e.Message.Contains("1s"));

        // Advance clock past expiry and verify auto-clear
        Interlocked.Exchange(ref clockTicks, baseTime.AddSeconds(3).Ticks);
        await WaitUntilAsync(() => events.Any(e => !e.IsLimited && string.IsNullOrEmpty(e.Message)));
        Assert.Contains(events, e => !e.IsLimited && string.IsNullOrEmpty(e.Message));

        // Dispose unsubscribes from pricing service
        monitor.Dispose();
        Assert.Equal(0, pricing.RateLimitSubscriberCount);
    }

    [Fact]
    public void NavigationService_Dispose_DisposesAllViewsWithoutFiringNavigationChanged()
    {
        var nav = new NavigationService();
        var first = new DisposableVm();
        var second = new DisposableVm();

        nav.NavigateTo(first);
        nav.NavigateTo(second);

        var firedAfterDispose = false;
        nav.NavigationChanged += () => firedAfterDispose = true;

        nav.Dispose();

        Assert.True(first.Disposed);
        Assert.True(second.Disposed);
        Assert.Null(nav.CurrentView);
        Assert.False(firedAfterDispose);
    }

    private static InventoryItemViewModel CreateItem(
        ulong id,
        string name,
        string mhn = "",
        string groupKey = "",
        float paintWear = 0f,
        bool canFetchPrice = false)
    {
        return new InventoryItemViewModel(new InventoryItem
        {
            Id = id,
            Name = name,
            BaseName = name,
            MarketHashName = mhn,
            GroupKey = groupKey,
            PaintWear = paintWear,
            CanFetchMarketPrice = canFetchPrice
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    private sealed class DisposableVm : ViewModelBase, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingSynchronizationContext : SynchronizationContext
    {
        public int PostCount { get; private set; }

        public override void Post(SendOrPostCallback d, object? state)
        {
            PostCount++;
            d(state);
        }
    }

    private sealed class StubPricingService : IPricingService
    {
        private Action<PriceFetchProgress>? _onProgress;
        private Action<PriceResult>? _onPriceFetched;
        private Action<RateLimitStatus>? _onRateLimit;

        public ConcurrentDictionary<string, (HashSet<string> Names, MarketPricePriority Priority)> Scopes { get; } = new();
        public ConcurrentQueue<string> CancelledScopes { get; } = new();
        public ConcurrentQueue<(string Name, MarketPricePriority Priority, bool ForceRefresh)> PriorityRequests { get; } = new();

        public RateLimitStatus CurrentRateLimitStatus { get; private set; } = new(false, null, 0, 2500, null);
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

        public void EmitRateLimit(RateLimitStatus status)
        {
            CurrentRateLimitStatus = status;
            _onRateLimit?.Invoke(status);
        }

        public Task StartPriceFetchAsync(uint appId, IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<PriceResult?> FetchSinglePriceAsync(string marketHashName, bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult<PriceResult?>(null);

        public Task<PriceFetchProgress> GetProgressAsync(CancellationToken ct = default)
            => Task.FromResult(new PriceFetchProgress(0, 0, 0, SessionStatus.Completed, null));

        public Task<PriceSummaryDto> GetSummaryAsync(IReadOnlyList<InventoryGroupDto> groups, CancellationToken ct = default)
            => Task.FromResult(new PriceSummaryDto(0, 0, 0, 0, null, groups));

        public Task<IReadOnlyList<PriceResult>> LoadCachedPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PriceResult>>([]);

        public Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(
            IEnumerable<string> marketHashNames, int appId = 730, bool includeStale = true, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, PriceResult>>(new Dictionary<string, PriceResult>());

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
            return Task.FromResult<PriceResult?>(new PriceResult(marketHashName, 2.50m, "steam_market", DateTime.UtcNow));
        }

        public Task<int> EnsureBulkPricesLoadedAsync(
            int appId = 730, IEnumerable<string>? targetMarketHashNames = null, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class StubItemDefinitionProvider : IItemDefinitionProvider
    {
        public uint AppId => 730;
        public string? GetMarketHashName(uint defIndex, int paintIndex, float paintWear, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0) => null;
        public string? GetItemName(uint defIndex) => null;
        public string? GetItemIconPath(uint defIndex, int paintIndex, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0)
            => defIndex == 555 ? "def-555-icon" : null;
        public string? GetPaintKitName(int paintIndex) => null;
        public string? GetStickerKitName(int stickerKitId) => null;
        public string? GetKeychainName(int keychainId) => null;
        public string? GetGraffitiTintName(int tintId) => null;
        public string? GetRarityColor(int rarity) => null;
        public string? GetQualityColor(int quality) => null;
        public string? GetStickerIconUrl(int stickerKitId) => $"sticker-{stickerKitId}";
        public string? GetKeychainIconUrl(int keychainId) => $"keychain-{keychainId}";
        public IReadOnlyList<ItemOriginInfo> GetItemOrigins(int paintIndex, uint defIndex, int stickerKitId = 0) => [];
        public IReadOnlyList<ContainerDropInfo> GetContainerDrops(uint defIndex) => [];
        public IReadOnlyList<WeaponInfo> GetSkinnableWeapons() => [];
        public IReadOnlyList<PaintKitInfo> GetPaintKitsForWeapon(uint defIndex) => [];
        public void PopulateIconCache(IReadOnlyDictionary<string, string> iconsByMarketHashName) { }
        public string? ResolveIconHash(string marketHashName) => marketHashName == "FromHash" ? "resolved-hash" : null;
    }
}
