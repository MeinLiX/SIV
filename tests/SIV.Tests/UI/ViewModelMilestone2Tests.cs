using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Domain.Games;
using SIV.UI.Services;
using SIV.UI.ViewModels;
using Xunit;

namespace SIV.Tests.UI;

public class ViewModelMilestone2Tests
{
    [Fact]
    public async Task CasketDetailViewModel_SecondFetchPrices_ResetsProgressBeforeAsyncLookup()
    {
        var pricing = new ControlledPricingService();
        var nav = new NavigationService();
        var settings = new TestSettings { UseBulkPriceFeed = false };
        var contents = new List<InventoryItem>
        {
            new() { Id = 1, Name = "Sticker A", BaseName = "Sticker", MarketHashName = "Sticker A", GroupKey = "g1", CanFetchMarketPrice = true },
            new() { Id = 2, Name = "Sticker B", BaseName = "Sticker", MarketHashName = "Sticker B", GroupKey = "g2", CanFetchMarketPrice = true }
        };

        using var vm = new CasketDetailViewModel(
            "Vault", null, contents, nav,
            pricingService: pricing, settingsService: settings, appId: 730, casketId: 101);

        // First run finishes at 2 / 2 (100%)
        await vm.FetchPricesCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.PricingTotal);
        Assert.Equal(2, vm.PricingCompleted);
        Assert.Equal(100, vm.PricingPercent);
        Assert.True(vm.FetchPricesCommand.CanExecute(null));

        // Block second run at GetCachedPricesAsync and inspect intermediate progress state
        var gate = new TaskCompletionSource<IReadOnlyDictionary<string, PriceResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        pricing.CachedPricesGate = gate;

        var secondRun = vm.FetchPricesCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.IsPricingRunning);

        Assert.True(vm.IsPricingRunning);
        Assert.False(vm.FetchPricesCommand.CanExecute(null));
        Assert.Equal(0, vm.PricingTotal);
        Assert.Equal(0, vm.PricingCompleted);
        Assert.Equal(0, vm.PricingPercent);
        Assert.Equal(1, vm.PricingProgressMax);
        Assert.True(vm.IsPricingIndeterminate);
        Assert.Equal("Fetching prices...", vm.PricingStatusText);

        gate.SetResult(new Dictionary<string, PriceResult>());
        await secondRun;

        Assert.False(vm.IsPricingRunning);
        Assert.True(vm.FetchPricesCommand.CanExecute(null));
        Assert.Equal(2, vm.PricingTotal);
        Assert.Equal(100, vm.PricingPercent);
    }

    [Fact]
    public void InventoryViewModel_LateProgressEventWhenNotRunning_IsIgnored()
    {
        var pricing = new ControlledPricingService();
        var nav = new NavigationService();
        var gc = new StubGCFactory(new StubGCService([]));
        using var vm = new InventoryViewModel(gc, pricing, nav, new TestSettings(), 730, autoLoadOnActivate: false);

        vm.StatusText = "Price fetch cancelled";
        Assert.False(vm.IsPricingRunning);

        pricing.EmitProgress(new PriceFetchProgress(50, 12, 1, SessionStatus.InProgress, null));

        Assert.Equal("Price fetch cancelled", vm.StatusText);
        Assert.Equal(0, vm.PricingTotal);
        Assert.Equal(0, vm.PricingProgress);
    }

    [Fact]
    public async Task PricedInventory_SearchParity_MatchesCustomNameStickersKeychainAndFloat()
    {
        var items = new List<InventoryItem>
        {
            new()
            {
                Id = 1,
                Name = "Storage Unit",
                BaseName = "Storage Unit",
                CustomName = "Cases 2026 Vault",
                GroupKey = "casket-group",
                IsCasket = true,
                CasketItemCount = 42
            },
            new()
            {
                Id = 2,
                Name = "AK-47 | Redline",
                BaseName = "AK-47",
                MarketHashName = "AK-47 | Redline (Field-Tested)",
                GroupKey = "ak-redline",
                PaintIndex = 282,
                SkinName = "Redline",
                PaintWear = 0.16123f,
                Stickers = [new InventorySticker { StickerId = 1, Name = "Katowice 2014" }],
                Keychain = new InventoryKeychain { KeychainId = 2, Name = "Lil' Ava" },
                Marketable = true,
                CanFetchMarketPrice = true
            }
        };

        var pricing = new ControlledPricingService();
        var nav = new NavigationService();
        var gc = new StubGCFactory(new StubGCService(items));
        using var invVm = new InventoryViewModel(gc, pricing, nav, new TestSettings { UseBulkPriceFeed = false }, 730);
        await invVm.LoadInventoryCommand.ExecuteAsync(null);

        // Inventory flat search matches CustomName
        invVm.IsGrouped = false;
        invVm.SearchText = "2026 Vault";
        await WaitUntilAsync(() => invVm.FilteredItems.Count == 1);
        Assert.Single(invVm.FilteredItems);
        Assert.Equal(1UL, invVm.FilteredItems[0].Id);

        // Inventory grouped search matches CustomName of casket inside group
        invVm.IsGrouped = true;
        Assert.Single(invVm.FilteredGroups);
        Assert.True(invVm.FilteredGroups[0].IsCasketGroup);

        // Casket flat search matches CustomName, Stickers, Keychain, and Float
        using var casketVm = new CasketDetailViewModel("Vault", null, items, nav, pricingService: pricing, settingsService: new TestSettings { UseBulkPriceFeed = false }, appId: 730, casketId: 77);
        casketVm.IsGrouped = false;

        casketVm.SearchText = "Katowice 2014";
        await WaitUntilAsync(() => casketVm.Items.Count == 1);
        Assert.Single(casketVm.Items);
        Assert.Equal(2UL, casketVm.Items[0].Id);

        casketVm.SearchText = string.Empty;
        await WaitUntilAsync(() => casketVm.Items.Count == 2);

        casketVm.SearchText = "Lil' Ava";
        await WaitUntilAsync(() => casketVm.Items.Count == 1);
        Assert.Single(casketVm.Items);
        Assert.Equal(2UL, casketVm.Items[0].Id);

        casketVm.SearchText = string.Empty;
        await WaitUntilAsync(() => casketVm.Items.Count == 2);

        casketVm.SearchText = "0.16123";
        await WaitUntilAsync(() => casketVm.Items.Count == 1);
        Assert.Single(casketVm.Items);
        Assert.Equal(2UL, casketVm.Items[0].Id);

        casketVm.SearchText = string.Empty;
        await WaitUntilAsync(() => casketVm.Items.Count == 2);

        casketVm.SearchText = "Cases 2026";
        await WaitUntilAsync(() => casketVm.Items.Count == 1);
        Assert.Single(casketVm.Items);
        Assert.Equal(1UL, casketVm.Items[0].Id);
    }

    [Fact]
    public async Task InventoryViewModel_SortChange_RebuildsFilteredItemsExactlyOnce()
    {
        var items = new List<InventoryItem>
        {
            new() { Id = 1, Name = "Beta", BaseName = "Beta", GroupKey = "b" },
            new() { Id = 2, Name = "Alpha", BaseName = "Alpha", GroupKey = "a" }
        };

        var pricing = new ControlledPricingService();
        var nav = new NavigationService();
        var gc = new StubGCFactory(new StubGCService(items));
        using var vm = new InventoryViewModel(gc, pricing, nav, new TestSettings { UseBulkPriceFeed = false }, 730);
        await vm.LoadInventoryCommand.ExecuteAsync(null);

        var filteredItemsChanges = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(InventoryViewModel.FilteredItems))
                filteredItemsChanges++;
        };

        // Switching Newest Desc -> Name Asc changes both Field and Direction
        vm.Sort.SelectedOption = SortState.AllOptions.First(o => o.Field == SortField.Name);
        Assert.Equal(1, filteredItemsChanges);
        Assert.Equal("Alpha", vm.FilteredItems[0].Name);

        // Toggling direction fires exactly once
        vm.ToggleSortDirectionCommand.Execute(null);
        Assert.Equal(2, filteredItemsChanges);
        Assert.Equal("Beta", vm.FilteredItems[0].Name);
    }

    [Fact]
    public async Task InventoryViewModel_RefreshPriceCancellation_DoesNotSetErrorMessage()
    {
        var pricing = new ControlledPricingService { CancelPriorityRequests = true };
        var nav = new NavigationService();
        var gc = new StubGCFactory(new StubGCService([]));
        using var vm = new InventoryViewModel(gc, pricing, nav, new TestSettings(), 730);

        var item = new InventoryItemViewModel(new InventoryItem
        {
            Id = 1,
            Name = "AK-47",
            MarketHashName = "AK-47 | Redline (Field-Tested)",
            CanFetchMarketPrice = true
        });
        var group = new InventoryGroupViewModel([item]);

        await vm.RefreshItemPriceCommand.ExecuteAsync(item);
        await vm.RefreshGroupPriceCommand.ExecuteAsync(group);

        Assert.False(vm.HasError);
        Assert.Null(vm.ErrorMessage);
        Assert.False(item.IsRefreshingPrice);
        Assert.False(group.IsRefreshingPrice);
    }

    [Fact]
    public async Task InventoryViewModel_ResolveHoverIconsAsync_ReassignsOriginsListReference()
    {
        var provider = new MutableOriginProvider();
        var gcService = new StubGCService([], onFetchIcons: () => provider.IconResolved = true);
        var gcFactory = new StubGCFactory(gcService, provider);
        var pricing = new ControlledPricingService();
        var nav = new NavigationService();
        using var vm = new InventoryViewModel(gcFactory, pricing, nav, new TestSettings(), 730);

        var initialOrigins = new List<ItemOriginInfo>
        {
            new() { Name = "Kilowatt Case", DefIndex = 0, IconUrl = string.Empty }
        };
        var item = new InventoryItemViewModel(new InventoryItem { Id = 1, DefIndex = 7, Name = "AK-47" })
        {
            Origins = initialOrigins
        };

        var originsNotified = false;
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(InventoryItemViewModel.Origins))
                originsNotified = true;
        };

        await vm.ResolveHoverIconsAsync(item, CancellationToken.None);

        Assert.True(originsNotified);
        Assert.NotSame(initialOrigins, item.Origins);
        Assert.Equal("resolved-kilowatt-hash", item.Origins[0].IconUrl);
    }

    [Fact]
    public async Task InventoryViewModel_CasketTotalPrice_SurvivesInventoryRefresh()
    {
        var casket = new InventoryItem
        {
            Id = 99,
            Name = "Storage Unit",
            BaseName = "Storage Unit",
            CustomName = "My Vault",
            GroupKey = "casket-group",
            IsCasket = true,
            CasketItemCount = 10
        };

        var gcService = new StubGCService([casket]);
        var gcFactory = new StubGCFactory(gcService);
        var pricing = new ControlledPricingService();
        var nav = new NavigationService();
        using var vm = new InventoryViewModel(gcFactory, pricing, nav, new TestSettings { UseBulkPriceFeed = false }, 730);

        CasketDetailViewModel? openedCasket = null;
        vm.ShowCasketDialog = casketVm => openedCasket = casketVm;

        await vm.LoadInventoryCommand.ExecuteAsync(null);
        await vm.OpenCasketItemCommand.ExecuteAsync(vm.Items[0]);

        Assert.NotNull(openedCasket);
        await WaitUntilAsync(() => !openedCasket!.IsBusy);
        openedCasket!.OnTotalPriceChanged?.Invoke(123.45m);
        await WaitUntilAsync(() => vm.Items[0].CasketTotalPriceUsd == 123.45m);
        Assert.Equal(123.45m, vm.Items[0].CasketTotalPriceUsd);
        Assert.Equal(123.45m, vm.PriceSummary.CasketTotalValue);

        // Reload inventory (creates brand new InventoryItemViewModel instances)
        var oldItemRef = vm.Items[0];
        await vm.LoadInventoryCommand.ExecuteAsync(null);
        Assert.NotSame(oldItemRef, vm.Items[0]);
        Assert.Equal(123.45m, vm.Items[0].CasketTotalPriceUsd);

        // Subsequent callback from still-open casket window updates the NEW item instance
        openedCasket.OnTotalPriceChanged?.Invoke(200.00m);
        await WaitUntilAsync(() => vm.Items[0].CasketTotalPriceUsd == 200.00m);
        Assert.Equal(200.00m, vm.Items[0].CasketTotalPriceUsd);
        Assert.Equal(200.00m, vm.PriceSummary.CasketTotalValue);

        openedCasket.Dispose();
    }

    [Fact]
    public async Task CasketDetailViewModel_DisposeDuringLoadContents_CancelsInFlightRequest()
    {
        var nav = new NavigationService();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var vm = new CasketDetailViewModel(
            "Slow Vault",
            null,
            [],
            nav,
            reloadContentsAsync: async (_, ct) =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    observedCancellation.SetResult(true);
                    throw;
                }
                return [];
            },
            casketId: 500);

        var loadTask = vm.LoadContentsAsync();
        await started.Task;

        vm.Dispose();

        Assert.True(await observedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loadTask);
    }

    [Fact]
    public async Task MainViewModel_DisposeUnsubscribesNavigation_AndLogoutHandlesErrors()
    {
        var auth = new StubAuthService { ThrowOnLogout = true };
        var nav = new NavigationService();
        var gc = new StubGCFactory(new StubGCService([]));
        var pricing = new ControlledPricingService();
        var settings = new TestSettings();
        var update = new StubUpdateService();

        var vm = new MainViewModel(auth, gc, pricing, settings, nav, update);
        var loggedOutFired = false;
        vm.LoggedOut += () => loggedOutFired = true;
        vm.IsLoggedIn = true;

        await vm.LogoutCommand.ExecuteAsync(null);

        Assert.True(loggedOutFired);
        Assert.False(vm.IsLoggedIn);
        Assert.IsType<AccountPickerViewModel>(vm.CurrentView);

        // Dispose unsubscribes from NavigationService.NavigationChanged
        var currentBeforeDispose = vm.CurrentView;
        vm.Dispose();
        nav.NavigateTo(new DummyViewModel());
        Assert.Same(currentBeforeDispose, vm.CurrentView);
    }

    [Fact]
    public async Task LoginViewModel_BlocksConcurrentLoginAndIgnoresLateQrAfterCancel()
    {
        var qrGate = new TaskCompletionSource<AuthResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string>? capturedUrlCallback = null;
        var auth = new StubAuthService
        {
            OnQrLogin = async (cb, ct) =>
            {
                capturedUrlCallback = cb;
                using var _ = ct.Register(() => qrGate.TrySetCanceled(ct));
                return await qrGate.Task;
            }
        };

        using var vm = new LoginViewModel(auth, onLoginSuccess: () => { });
        var qrTask = vm.LoginViaQrCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.IsBusy && capturedUrlCallback is not null);

        Assert.False(vm.LoginCommand.CanExecute(null));
        Assert.False(vm.LoginViaQrCommand.CanExecute(null));

        vm.CancelQrCommand.Execute(null);
        await qrTask;

        // Late callback arriving after cancel must NOT repopulate QrCodePngBytes
        capturedUrlCallback?.Invoke("https://s.team/q/1/late");
        Assert.Null(vm.QrCodePngBytes);
        Assert.False(vm.IsQrMode);
        Assert.True(vm.LoginCommand.CanExecute(null));
    }

    [Fact]
    public async Task PreviewViewModel_WeaponChange_TriggersSingleUpdateAndObservesNetworkErrors()
    {
        var fetchCalls = 0;
        var provider = new PreviewStubProvider();
        var gcService = new StubGCService([], onFetchIcons: () =>
        {
            Interlocked.Increment(ref fetchCalls);
            throw new InvalidOperationException("Market offline");
        });
        var gcFactory = new StubGCFactory(gcService, provider);
        var nav = new NavigationService();

        using var vm = new PreviewViewModel(gcFactory.GetItemDefinitionProvider(730)!, gcFactory, 730, nav);

        // Select weapon then paint kit (triggers failed network lookup -> caught cleanly)
        vm.SelectedWeapon = vm.Weapons[0];
        vm.SelectedPaintKit = vm.PaintKits[0];
        await WaitUntilAsync(() => !vm.IsLoadingIcon && vm.HasError);

        Assert.Equal(1, fetchCalls);
        Assert.Equal("Market offline", vm.ErrorMessage);
        Assert.False(vm.IsLoadingIcon);

        // Switching to weapon 2 while SelectedPaintKit was non-null must NOT fire a redundant icon lookup
        var kitRequestsBefore = provider.PaintKitRequests;
        vm.SelectedWeapon = vm.Weapons[1];
        Assert.Equal(kitRequestsBefore + 1, provider.PaintKitRequests);
        Assert.Null(vm.SelectedPaintKit);
        Assert.Equal(1, fetchCalls);
    }

    [Fact]
    public async Task SettingsViewModel_InvalidEnumIndices_FallBackToSavedValues()
    {
        var settings = new TestSettings { Theme = AppTheme.Light, OpenLinkIn = OpenLinkIn.SteamApp };
        var nav = new NavigationService();
        var vm = new SettingsViewModel(settings, nav);

        vm.SelectedThemeIndex = -1;
        vm.SelectedOpenLinkInIndex = 999;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(AppTheme.Light, settings.Theme);
        Assert.Equal(OpenLinkIn.SteamApp, settings.OpenLinkIn);
        Assert.Equal((int)AppTheme.Light, vm.SelectedThemeIndex);
        Assert.Equal((int)OpenLinkIn.SteamApp, vm.SelectedOpenLinkInIndex);
    }

    [Fact]
    public async Task AccountPickerRemoveErrorAndGameSelectorDisposeCancellation_HandledCleanly()
    {
        var saved = new SavedAccount("alice", "76561198000000001", "Alice", "", DateTime.UtcNow);
        var auth = new StubAuthService { SavedAccounts = [saved], ThrowOnRemove = true };
        var picker = new AccountPickerViewModel(auth, () => { }, _ => { }, () => { });
        await WaitUntilAsync(() => picker.Accounts.Count == 1);

        await picker.RemoveAccountCommand.ExecuteAsync(saved);
        Assert.True(picker.HasError);
        Assert.Single(picker.Accounts);

        // GameSelectorViewModel cancels in-flight GetInventoryCountAsync on Dispose
        var countStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var countCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gcService = new StubGCService([], onGetCount: async ct =>
        {
            countStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }
            catch (OperationCanceledException)
            {
                countCancelled.SetResult(true);
                throw;
            }
        });
        var selector = new GameSelectorViewModel(new StubGCFactory(gcService), _ => { });
        await countStarted.Task;
        selector.Dispose();

        Assert.True(await countCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    private sealed class DummyViewModel : ViewModelBase { }

    private sealed class DummyGame : IGameDefinition
    {
        public uint AppId => 730;
        public string Name => "Counter-Strike 2";
        public string ShortName => "CS2";
        public string IconPath => string.Empty;
    }

    private sealed class StubGCFactory(IGCService service, IItemDefinitionProvider? provider = null) : IGCServiceFactory
    {
        public IReadOnlyList<IGameDefinition> SupportedGames { get; } = [new DummyGame()];
        public IGCService Create(IGameDefinition game) => service;
        public IItemDefinitionProvider? GetItemDefinitionProvider(uint appId) => provider;
    }

    private sealed class StubGCService(
        IReadOnlyList<InventoryItem> items,
        Action? onFetchIcons = null,
        Func<CancellationToken, Task<int?>>? onGetCount = null) : IGCService
    {
        public uint AppId => 730;
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<InventoryItem>> RequestInventoryAsync(CancellationToken ct = default) => Task.FromResult(items);
        public Task<IReadOnlyList<InventoryItem>> RequestCasketContentsAsync(ulong casketId, bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<InventoryItem>>([]);
        public Task<int?> GetInventoryCountAsync(CancellationToken ct = default)
            => onGetCount is not null ? onGetCount(ct) : Task.FromResult<int?>(items.Count);
        public Task FetchIconsFromMarketAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
        {
            onFetchIcons?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class ControlledPricingService : IPricingService
    {
        private Action<PriceFetchProgress>? _onProgress;
        private Action<PriceResult>? _onPriceFetched;
        private Action<RateLimitStatus>? _onRateLimit;

        public TaskCompletionSource<IReadOnlyDictionary<string, PriceResult>>? CachedPricesGate { get; set; }
        public bool CancelPriorityRequests { get; set; }
        public RateLimitStatus CurrentRateLimitStatus => new(false, null, 0, 2500, null);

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

        public void EmitProgress(PriceFetchProgress progress) => _onProgress?.Invoke(progress);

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
        {
            if (CachedPricesGate is not null)
            {
                var gate = CachedPricesGate;
                CachedPricesGate = null;
                return gate.Task;
            }
            return Task.FromResult<IReadOnlyDictionary<string, PriceResult>>(new Dictionary<string, PriceResult>());
        }

        public void UpdateScope(string scopeId, IReadOnlyCollection<string> marketHashNames, MarketPricePriority priority, int appId = 730) { }
        public void CancelScope(string scopeId) { }

        public Task<PriceResult?> RequestPriorityPriceAsync(
            string marketHashName, MarketPricePriority priority, int appId = 730, bool forceRefresh = false, CancellationToken ct = default)
        {
            if (CancelPriorityRequests)
                throw new OperationCanceledException();
            return Task.FromResult<PriceResult?>(new PriceResult(marketHashName, 1.50m, "steam_market", DateTime.UtcNow));
        }

        public Task<int> EnsureBulkPricesLoadedAsync(
            int appId = 730, IEnumerable<string>? targetMarketHashNames = null, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class MutableOriginProvider : IItemDefinitionProvider
    {
        public bool IconResolved { get; set; }
        public uint AppId => 730;
        public string? GetMarketHashName(uint defIndex, int paintIndex, float paintWear, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0) => null;
        public string? GetItemName(uint defIndex) => null;
        public string? GetItemIconPath(uint defIndex, int paintIndex, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0) => null;
        public string? GetPaintKitName(int paintIndex) => null;
        public string? GetStickerKitName(int stickerKitId) => null;
        public string? GetKeychainName(int keychainId) => null;
        public string? GetGraffitiTintName(int tintId) => null;
        public string? GetRarityColor(int rarity) => null;
        public string? GetQualityColor(int quality) => null;
        public string? GetStickerIconUrl(int stickerKitId) => null;
        public string? GetKeychainIconUrl(int keychainId) => null;
        public IReadOnlyList<ItemOriginInfo> GetItemOrigins(int paintIndex, uint defIndex, int stickerKitId = 0) => [];
        public IReadOnlyList<ContainerDropInfo> GetContainerDrops(uint defIndex) => [];
        public IReadOnlyList<WeaponInfo> GetSkinnableWeapons() => [];
        public IReadOnlyList<PaintKitInfo> GetPaintKitsForWeapon(uint defIndex) => [];
        public void PopulateIconCache(IReadOnlyDictionary<string, string> iconsByMarketHashName) { }
        public string? ResolveIconHash(string marketHashName)
            => IconResolved && marketHashName == "Kilowatt Case" ? "resolved-kilowatt-hash" : null;
    }

    private sealed class PreviewStubProvider : IItemDefinitionProvider
    {
        public int PaintKitRequests { get; private set; }
        public uint AppId => 730;
        public string? GetMarketHashName(uint defIndex, int paintIndex, float paintWear, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0)
            => $"Weapon-{defIndex} | Kit-{paintIndex}";
        public string? GetItemName(uint defIndex) => $"Weapon-{defIndex}";
        public string? GetItemIconPath(uint defIndex, int paintIndex, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0) => null;
        public string? GetPaintKitName(int paintIndex) => $"Kit-{paintIndex}";
        public string? GetStickerKitName(int stickerKitId) => null;
        public string? GetKeychainName(int keychainId) => null;
        public string? GetGraffitiTintName(int tintId) => null;
        public string? GetRarityColor(int rarity) => null;
        public string? GetQualityColor(int quality) => null;
        public string? GetStickerIconUrl(int stickerKitId) => null;
        public string? GetKeychainIconUrl(int keychainId) => null;
        public IReadOnlyList<ItemOriginInfo> GetItemOrigins(int paintIndex, uint defIndex, int stickerKitId = 0) => [];
        public IReadOnlyList<ContainerDropInfo> GetContainerDrops(uint defIndex) => [];
        public IReadOnlyList<WeaponInfo> GetSkinnableWeapons() => [new(7, "AK-47"), new(9, "AWP")];
        public IReadOnlyList<PaintKitInfo> GetPaintKitsForWeapon(uint defIndex)
        {
            PaintKitRequests++;
            return [new(282, "Redline")];
        }
        public void PopulateIconCache(IReadOnlyDictionary<string, string> iconsByMarketHashName) { }
        public string? ResolveIconHash(string marketHashName) => null;
    }

    private sealed class StubAuthService : IAuthService
    {
        public IReadOnlyList<SavedAccount> SavedAccounts { get; set; } = [];
        public bool ThrowOnLogout { get; set; }
        public bool ThrowOnRemove { get; set; }
        public Func<Action<string>, CancellationToken, Task<AuthResult>>? OnQrLogin { get; set; }
        public bool IsLoggedIn { get; set; }
        public string? CurrentSteamId { get; set; } = "76561198000000001";

        public Task<AuthResult> LoginAsync(string username, string password, string? twoFactorCode, CancellationToken ct = default)
            => Task.FromResult(new AuthResult(AuthResultType.Success));

        public Task<AuthResult> LoginViaQrAsync(Action<string> onChallengeUrlChanged, CancellationToken ct = default)
            => OnQrLogin is not null ? OnQrLogin(onChallengeUrlChanged, ct) : Task.FromResult(new AuthResult(AuthResultType.Success));

        public Task<AuthResult> RestoreAccountSessionAsync(string accountName, CancellationToken ct = default)
            => Task.FromResult(new AuthResult(AuthResultType.Success));

        public Task LogoutAsync()
            => ThrowOnLogout ? Task.FromException(new IOException("Logout failed")) : Task.CompletedTask;

        public Task<IReadOnlyList<SavedAccount>> GetSavedAccountsAsync()
            => Task.FromResult(SavedAccounts);

        public Task RemoveAccountAsync(string accountName)
            => ThrowOnRemove ? Task.FromException(new IOException("Delete failed")) : Task.CompletedTask;

        public Task<SteamPlayerProfile?> FetchProfileAsync(CancellationToken ct = default)
            => Task.FromResult<SteamPlayerProfile?>(new SteamPlayerProfile("Player", ""));
    }

    private sealed class StubUpdateService : IUpdateService
    {
        public Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default) => Task.FromResult<UpdateInfo?>(null);
        public void LaunchUpdater(UpdateInfo update) { }
    }

    private sealed class TestSettings : ISettingsService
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
