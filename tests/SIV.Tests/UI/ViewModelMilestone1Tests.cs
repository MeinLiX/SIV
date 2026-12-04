using System.Collections.Concurrent;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.UI.Services;
using SIV.UI.ViewModels;
using Xunit;

namespace SIV.Tests.UI;

public class ViewModelMilestone1Tests
{
    [Fact]
    public void InventoryItemViewModel_PriceUsdChange_NotifiesPriceDisplayTextAndHasPrice()
    {
        var vm = new InventoryItemViewModel(new InventoryItem { Id = 1, Name = "AK-47" });
        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        Assert.False(vm.HasPrice);
        Assert.Equal(string.Empty, vm.PriceDisplayText);

        vm.PriceUsd = 42.50m;

        Assert.True(vm.HasPrice);
        Assert.Equal("$42.50", vm.PriceDisplayText);
        Assert.Contains(nameof(InventoryItemViewModel.PriceDisplayText), notified);
        Assert.Contains(nameof(InventoryItemViewModel.HasPrice), notified);
    }

    [Fact]
    public void ViewModelBase_HasErrorAndClearError_NotifyProperly()
    {
        var vm = new DummyDisposableViewModel();
        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        Assert.False(vm.HasError);

        vm.ErrorMessage = "Auth failed";
        Assert.True(vm.HasError);
        Assert.Contains(nameof(ViewModelBase.HasError), notified);

        notified.Clear();
        vm.ClearError();
        Assert.False(vm.HasError);
        Assert.Null(vm.ErrorMessage);
        Assert.Contains(nameof(ViewModelBase.HasError), notified);
    }

    [Fact]
    public void NavigationService_DisposesLeavingAndClearedViewModels()
    {
        var nav = new NavigationService();
        var first = new DummyDisposableViewModel();
        var second = new DummyDisposableViewModel();

        nav.NavigateTo(first);
        nav.NavigateTo(second);
        Assert.False(first.Disposed);
        Assert.False(second.Disposed);

        nav.GoBack();
        Assert.True(second.Disposed);
        Assert.False(first.Disposed);
        Assert.Same(first, nav.CurrentView);

        nav.ClearHistory();
        Assert.True(first.Disposed);
        Assert.Null(nav.CurrentView);
    }

    [Fact]
    public async Task CasketDetailViewModel_SharesItemInstancesAndReportsUnfilteredTotal()
    {
        var nav = new NavigationService();
        var pricing = new FakePricingService(new Dictionary<string, decimal>
        {
            ["Case A"] = 2.00m,
            ["Skin B"] = 10.00m
        });

        var contents = new List<InventoryItem>
        {
            new() { Id = 1, Name = "Case A", BaseName = "Case A", MarketHashName = "Case A", GroupKey = "g1", CanFetchMarketPrice = true },
            new() { Id = 2, Name = "Case A", BaseName = "Case A", MarketHashName = "Case A", GroupKey = "g1", CanFetchMarketPrice = true },
            new() { Id = 3, Name = "Skin B", BaseName = "AK-47", MarketHashName = "Skin B", GroupKey = "g2", CanFetchMarketPrice = true }
        };

        var reportedTotals = new ConcurrentQueue<decimal>();
        using var vm = new CasketDetailViewModel(
            "My Vault",
            "Desc",
            contents,
            nav,
            pricingService: pricing,
            appId: 730);
        vm.OnTotalPriceChanged = total => reportedTotals.Enqueue(total);

        // Wait for initial fire-and-forget cache load
        await WaitUntilAsync(() => vm.PriceSummary.TotalValue == 14.00m);

        // Verify shared instances between Groups (default IsGrouped=true) and Items (IsGrouped=false)
        var groupCaseA = vm.Groups.First(g => g.MarketHashName == "Case A").Items.First(i => i.Id == 1);
        vm.IsGrouped = false;
        var flatCaseA = vm.Items.First(i => i.Id == 1);
        Assert.Same(flatCaseA, groupCaseA);

        // Total of all 3 items = 2 + 2 + 10 = 14.00
        Assert.Equal(14.00m, vm.PriceSummary.TotalValue);

        // Filtering by "Case" narrows displayed PriceSummary to 4.00,
        // but OnTotalPriceChanged MUST still report unfiltered 14.00!
        while (reportedTotals.TryDequeue(out _)) { }
        vm.SearchText = "Case";
        await WaitUntilAsync(() => vm.PriceSummary.TotalValue == 4.00m && !reportedTotals.IsEmpty);

        Assert.Equal(4.00m, vm.PriceSummary.TotalValue);
        Assert.NotEmpty(reportedTotals);
        Assert.All(reportedTotals, total => Assert.Equal(14.00m, total));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    [Fact]
    public void InventoryViewModel_Dispose_UnsubscribesFromPricingService()
    {
        var pricing = new FakePricingService();
        var nav = new NavigationService();
        var gc = new FakeGCServiceFactory();

        var vm = new InventoryViewModel(gc, pricing, nav, new FakeSettingsService(), 730, autoLoadOnActivate: false);
        Assert.Equal(1, pricing.PriceFetchedSubscriberCount);
        Assert.Equal(1, pricing.ProgressSubscriberCount);

        vm.Dispose();

        Assert.Equal(0, pricing.PriceFetchedSubscriberCount);
        Assert.Equal(0, pricing.ProgressSubscriberCount);
    }

    [Fact]
    public async Task SettingsViewModel_TracksHasChangesClampsValuesAndSavesUseBulkPriceFeed()
    {
        var settings = new FakeSettingsService();
        var nav = new NavigationService();
        var vm = new SettingsViewModel(settings, nav);

        Assert.False(vm.HasChanges);
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.UseBulkPriceFeed = false;
        vm.PriceRequestDelayMs = 10; // below min 200 -> should clamp
        vm.PriceMaxConcurrency = 99; // above max 16 -> should clamp
        Assert.True(vm.HasChanges);
        Assert.True(vm.SaveCommand.CanExecute(null));

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(vm.HasChanges);
        Assert.False(settings.UseBulkPriceFeed);
        Assert.Equal(200, settings.PriceRequestDelayMs);
        Assert.Equal(16, settings.PriceMaxConcurrency);
    }

    [Fact]
    public void GameSelectorViewModel_AutoSelectsSingleGameAndUpdatesCanConnectOnNull()
    {
        var gc = new SingleGameGCFactory();
        var vm = new GameSelectorViewModel(gc, _ => { });

        Assert.NotNull(vm.SelectedGame);
        Assert.True(vm.SelectGameCommand.CanExecute(null));

        vm.SelectedGame = null;
        Assert.False(vm.SelectGameCommand.CanExecute(null));
    }

    private sealed class DummyDisposableViewModel : ViewModelBase, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakePricingService(Dictionary<string, decimal>? cache = null) : IPricingService
    {
        private readonly Dictionary<string, decimal> _cache = cache ?? new();
        private Action<PriceFetchProgress>? _onProgress;
        private Action<PriceResult>? _onPriceFetched;
        private Action<RateLimitStatus>? _onRateLimit;

        public RateLimitStatus CurrentRateLimitStatus => new(false, null, 0, 2500, null);
        public int ProgressSubscriberCount => _onProgress?.GetInvocationList().Length ?? 0;
        public int PriceFetchedSubscriberCount => _onPriceFetched?.GetInvocationList().Length ?? 0;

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

        public Task<IReadOnlyList<PriceResult>> LoadCachedPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
        {
            var results = marketHashNames
                .Where(_cache.ContainsKey)
                .Select(n => new PriceResult(n, _cache[n], "cache", DateTime.UtcNow, FromCache: true))
                .ToList();
            return Task.FromResult<IReadOnlyList<PriceResult>>(results);
        }

        public Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(
            IEnumerable<string> marketHashNames, int appId = 730, bool includeStale = true, CancellationToken ct = default)
        {
            var dict = marketHashNames
                .Where(_cache.ContainsKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(n => n, n => new PriceResult(n, _cache[n], "cache", DateTime.UtcNow, FromCache: true), StringComparer.OrdinalIgnoreCase);
            return Task.FromResult<IReadOnlyDictionary<string, PriceResult>>(dict);
        }

        public Task StartPriceFetchAsync(uint appId, IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<PriceResult?> FetchSinglePriceAsync(string marketHashName, bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult<PriceResult?>(null);

        public Task<PriceFetchProgress> GetProgressAsync(CancellationToken ct = default)
            => Task.FromResult(new PriceFetchProgress(0, 0, 0, SessionStatus.Completed, null));

        public Task<PriceSummaryDto> GetSummaryAsync(IReadOnlyList<InventoryGroupDto> groups, CancellationToken ct = default)
            => Task.FromResult(new PriceSummaryDto(0, 0, 0, 0, null, groups));

        public void UpdateScope(string scopeId, IReadOnlyCollection<string> marketHashNames, MarketPricePriority priority, int appId = 730) { }
        public void CancelScope(string scopeId) { }

        public Task<PriceResult?> RequestPriorityPriceAsync(
            string marketHashName, MarketPricePriority priority, int appId = 730, bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult<PriceResult?>(null);

        public Task<int> EnsureBulkPricesLoadedAsync(
            int appId = 730, IEnumerable<string>? targetMarketHashNames = null, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class FakeInventoryService : IInventoryService
    {
        public Task<IReadOnlyList<InventoryItem>> GetInventoryAsync(uint appId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<InventoryItem>>([]);
        public Task<IReadOnlyList<InventoryItem>> GetCasketContentsAsync(uint appId, ulong casketId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<InventoryItem>>([]);
    }

    private sealed class FakeGCServiceFactory : IGCServiceFactory
    {
        public IGCService Create(SIV.Domain.Games.IGameDefinition game) => throw new NotSupportedException();
        public IItemDefinitionProvider? GetItemDefinitionProvider(uint appId) => null;
        public IReadOnlyList<SIV.Domain.Games.IGameDefinition> SupportedGames => [];
    }

    private sealed class SingleGameGCFactory : IGCServiceFactory
    {
        public IGCService Create(SIV.Domain.Games.IGameDefinition game) => throw new NotSupportedException();
        public IItemDefinitionProvider? GetItemDefinitionProvider(uint appId) => null;
        public IReadOnlyList<SIV.Domain.Games.IGameDefinition> SupportedGames { get; } = [new DummyGame()];
    }

    private sealed class DummyGame : SIV.Domain.Games.IGameDefinition
    {
        public uint AppId => 730;
        public string Name => "Counter-Strike 2";
        public string ShortName => "CS2";
        public string IconPath => string.Empty;
    }

    private sealed class FakeSettingsService : ISettingsService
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
