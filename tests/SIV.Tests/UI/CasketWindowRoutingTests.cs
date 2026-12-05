using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Domain.Games;
using SIV.UI.Services;
using SIV.UI.ViewModels;
using Xunit;

namespace SIV.Tests.UI;

public class CasketWindowRoutingTests
{
    [Fact]
    public async Task InventoryAndGroupDetailViewModels_RouteCasketOpensThroughWindowServiceAndDeduplicate()
    {
        var casket1 = new InventoryItem
        {
            Id = 5001,
            Name = "Storage Unit",
            BaseName = "Storage Unit",
            CustomName = "Cases Alpha",
            GroupKey = "casket-group",
            IsCasket = true,
            CasketItemCount = 12
        };
        var casket2 = new InventoryItem
        {
            Id = 5002,
            Name = "Storage Unit",
            BaseName = "Storage Unit",
            CustomName = "Cases Beta",
            GroupKey = "casket-group",
            IsCasket = true,
            CasketItemCount = 24
        };

        var windowService = new SpyCasketWindowService();
        var nav = new NavigationService();
        var pricing = new StubPricingService();
        var gc = new StubGCFactory(new StubGCService([casket1, casket2]));

        using var invVm = new InventoryViewModel(
            gc, pricing, nav, new FakeSettings { UseBulkPriceFeed = false }, 730,
            autoLoadOnActivate: false,
            casketWindowService: windowService);

        nav.NavigateTo(invVm);
        await invVm.LoadInventoryCommand.ExecuteAsync(null);

        // Navigate to Group Details (simulating InventoryPage.OnNavigatedFrom nulling ShowCasketDialog)
        invVm.ShowCasketDialog = null;
        invVm.OpenGroupDetailsCommand.Execute(invVm.Groups[0]);

        var groupDetailVm = Assert.IsType<InventoryGroupDetailViewModel>(nav.CurrentView);

        // Opening casket 5001 from Group Details MUST route to ICasketWindowService, NOT MainWindow frame navigation!
        await groupDetailVm.OpenCasketItemCommand.ExecuteAsync(groupDetailVm.Items[0]);

        Assert.Same(groupDetailVm, nav.CurrentView);
        Assert.Single(windowService.Opened);
        Assert.Equal(5001UL, windowService.Opened[0].CasketId);
        var openedVm = Assert.IsType<CasketDetailViewModel>(windowService.Opened[0].ViewModel);
        Assert.Equal("Cases Alpha", openedVm.CasketName);
        Assert.Equal(5001UL, openedVm.CasketId);

        // Opening casket 5001 a second time MUST activate existing window instead of creating a duplicate!
        await groupDetailVm.OpenCasketItemCommand.ExecuteAsync(groupDetailVm.Items[0]);
        await invVm.OpenCasketItemCommand.ExecuteAsync(invVm.Items[0]);

        Assert.Single(windowService.Opened);
        Assert.Equal(2, windowService.ActivationCount);

        // Opening a different casket (5002) opens a second window cleanly
        await groupDetailVm.OpenCasketItemCommand.ExecuteAsync(groupDetailVm.Items[1]);
        Assert.Equal(2, windowService.Opened.Count);
        Assert.Equal(5002UL, windowService.Opened[1].CasketId);

        foreach (var (_, vmObj) in windowService.Opened)
            (vmObj as IDisposable)?.Dispose();
    }

    private sealed class SpyCasketWindowService : ICasketWindowService
    {
        public List<(ulong CasketId, object ViewModel)> Opened { get; } = [];
        public int ActivationCount { get; private set; }

        public bool TryActivateExisting(ulong casketId)
        {
            if (Opened.Any(o => o.CasketId == casketId))
            {
                ActivationCount++;
                return true;
            }
            return false;
        }

        public void OpenCasketWindow(ulong casketId, object viewModel)
        {
            Opened.Add((casketId, viewModel));
        }

        public void CloseAll() => Opened.Clear();
    }

    private sealed class DummyGame : IGameDefinition
    {
        public uint AppId => 730;
        public string Name => "Counter-Strike 2";
        public string ShortName => "CS2";
        public string IconPath => string.Empty;
    }

    private sealed class StubGCFactory(IGCService service) : IGCServiceFactory
    {
        public IReadOnlyList<IGameDefinition> SupportedGames { get; } = [new DummyGame()];
        public IGCService Create(IGameDefinition game) => service;
        public IItemDefinitionProvider? GetItemDefinitionProvider(uint appId) => null;
    }

    private sealed class StubGCService(IReadOnlyList<InventoryItem> items) : IGCService
    {
        public uint AppId => 730;
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<InventoryItem>> RequestInventoryAsync(CancellationToken ct = default) => Task.FromResult(items);
        public Task<IReadOnlyList<InventoryItem>> RequestCasketContentsAsync(ulong casketId, bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<InventoryItem>>([]);
        public Task<int?> GetInventoryCountAsync(CancellationToken ct = default) => Task.FromResult<int?>(items.Count);
        public Task FetchIconsFromMarketAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubPricingService : IPricingService
    {
        public RateLimitStatus CurrentRateLimitStatus => new(false, null, 0, 2500, null);

        public event Action<PriceFetchProgress>? OnProgressChanged { add { } remove { } }
        public event Action<PriceResult>? OnPriceFetched { add { } remove { } }
        public event Action<RateLimitStatus>? OnRateLimitStateChanged { add { } remove { } }

        public Task StartPriceFetchAsync(uint appId, IReadOnlyList<string> marketHashNames, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PriceResult?> FetchSinglePriceAsync(string marketHashName, bool forceRefresh = false, CancellationToken ct = default) => Task.FromResult<PriceResult?>(null);
        public Task<PriceFetchProgress> GetProgressAsync(CancellationToken ct = default) => Task.FromResult(new PriceFetchProgress(0, 0, 0, SessionStatus.Completed, null));
        public Task<PriceSummaryDto> GetSummaryAsync(IReadOnlyList<InventoryGroupDto> groups, CancellationToken ct = default) => Task.FromResult(new PriceSummaryDto(0, 0, 0, 0, null, groups));
        public Task<IReadOnlyList<PriceResult>> LoadCachedPricesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PriceResult>>([]);
        public Task<IReadOnlyDictionary<string, PriceResult>> GetCachedPricesAsync(IEnumerable<string> marketHashNames, int appId = 730, bool includeStale = true, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, PriceResult>>(new Dictionary<string, PriceResult>());
        public void UpdateScope(string scopeId, IReadOnlyCollection<string> marketHashNames, MarketPricePriority priority, int appId = 730) { }
        public void CancelScope(string scopeId) { }
        public Task<PriceResult?> RequestPriorityPriceAsync(string marketHashName, MarketPricePriority priority, int appId = 730, bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult<PriceResult?>(null);
        public Task<int> EnsureBulkPricesLoadedAsync(int appId = 730, IEnumerable<string>? targetMarketHashNames = null, CancellationToken ct = default)
            => Task.FromResult(0);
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
