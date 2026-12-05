using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.UI.Services;
using System.Collections.ObjectModel;

namespace SIV.UI.ViewModels;

public partial class InventoryViewModel : PricedInventoryViewModelBase
{
    private readonly IGCServiceFactory _gcFactory;
    private readonly INavigationService _navigation;
    private readonly uint _appId;
    private readonly Dictionary<ulong, decimal> _knownCasketTotals = [];
    private ICasketWindowService? _casketWindowService;
    private bool _shouldAutoLoadOnActivate;

    private IReadOnlyList<InventoryItem> _allItems = [];
    private Dictionary<uint, string> _iconByDefIndex = [];

    public Action<CasketDetailViewModel>? ShowCasketDialog { get; set; }

    [ObservableProperty]
    private ObservableCollection<InventoryGroupViewModel> _groups = [];

    [ObservableProperty]
    private ObservableCollection<InventoryGroupViewModel> _filteredGroups = [];

    [ObservableProperty]
    private ObservableCollection<InventoryItemViewModel> _items = [];

    [ObservableProperty]
    private ObservableCollection<InventoryItemViewModel> _filteredItems = [];

    [ObservableProperty]
    private bool _hideNonMarketable;

    [ObservableProperty]
    private bool _hasLoadedOnce;

    public override string Title => "Inventory";

    public bool ShowInitialLoadCta => !HasLoadedOnce && !IsBusy;
    public bool ShowInitialLoadingIndicator => !HasLoadedOnce && IsBusy;
    public bool ShowToolbarLoadingState => HasLoadedOnce && IsBusy;
    public bool ShowToolbarStatusText => ShowToolbarLoadingState && !string.IsNullOrWhiteSpace(StatusText);

    protected override uint MarketAppId => _appId;
    protected override int EffectiveAppId => (int)_appId;
    protected override IReadOnlyList<InventoryItemViewModel> AllSourceItems => Items;
    protected override IReadOnlyList<InventoryGroupViewModel> AllSourceGroups => Groups;

    public InventoryViewModel(
        IGCServiceFactory gcFactory,
        IPricingService pricingService,
        INavigationService navigation,
        ISettingsService settingsService,
        uint appId,
        bool autoLoadOnActivate = false,
        ICasketWindowService? casketWindowService = null)
        : base(pricingService, settingsService, scopePrefix: "inventory", initialIsGrouped: false)
    {
        _gcFactory = gcFactory;
        _navigation = navigation;
        _appId = appId;
        _shouldAutoLoadOnActivate = autoLoadOnActivate;
        _casketWindowService = casketWindowService;

        pricingService.OnProgressChanged += OnPricingProgress;
    }

    public void AttachCasketWindowService(ICasketWindowService casketWindowService)
    {
        ArgumentNullException.ThrowIfNull(casketWindowService);
        _casketWindowService = casketWindowService;
    }

    partial void OnHideNonMarketableChanged(bool value) => ApplyFilter(markAllDirty: true);

    partial void OnHasLoadedOnceChanged(bool value) => NotifyLoadStateProperties();

    protected override void OnIsBusyChangedCore(bool value) => NotifyLoadStateProperties();

    protected override void OnStatusTextChangedCore(string? value)
        => OnPropertyChanged(nameof(ShowToolbarStatusText));

    private void NotifyLoadStateProperties()
    {
        OnPropertyChanged(nameof(ShowInitialLoadCta));
        OnPropertyChanged(nameof(ShowInitialLoadingIndicator));
        OnPropertyChanged(nameof(ShowToolbarLoadingState));
        OnPropertyChanged(nameof(ShowToolbarStatusText));
    }

    public void EnsureInitialLoadStarted()
    {
        if (!_shouldAutoLoadOnActivate || HasLoadedOnce || IsBusy)
            return;

        _shouldAutoLoadOnActivate = false;
        LoadInventoryCommand.Execute(null);
    }

    [RelayCommand]
    private async Task LoadInventoryAsync(CancellationToken ct)
    {
        if (IsDisposed)
            return;

        IsBusy = true;
        StatusText = "Connecting to Game Coordinator...";
        ErrorMessage = null;
        CancelBulkPricesLoad();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, LifecycleToken);
        var token = linked.Token;

        try
        {
            var gameDef = _gcFactory.SupportedGames.First(g => g.AppId == _appId);
            var gcService = _gcFactory.Create(gameDef);

            if (!gcService.IsConnected)
                await gcService.DisconnectAsync();

            await gcService.ConnectAsync(token);

            StatusText = "Requesting inventory...";
            _allItems = await gcService.RequestInventoryAsync(token);
            if (IsDisposed || token.IsCancellationRequested)
                return;

            BuildGroups();
            HasLoadedOnce = true;

            StatusText = "Loading cached prices...";
            await LoadCachedPricesAsync(token);
            if (IsDisposed || token.IsCancellationRequested)
                return;

            TriggerBulkPricesLoadIfEnabled();
            StatusText = $"Loaded {_allItems.Count} items";
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed)
                StatusText = "Cancelled";
        }
        catch (TimeoutException)
        {
            if (!IsDisposed)
            {
                var logPath = GetLogDirectory();
                StatusText = "Inventory request timed out";
                ErrorMessage = $"CS2 inventory loading timed out. Logs: {logPath}";
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                StatusText = null;
                ErrorMessage = ex.Message;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void RequestHoverPrice(InventoryItemViewModel item)
        => ViewportCoordinator.RequestHoverPrice(item);

    public void CancelHoverPrice()
        => ViewportCoordinator.CancelHoverPrice();

    [RelayCommand]
    private async Task OpenCasketItemAsync(InventoryItemViewModel item, CancellationToken ct)
    {
        if (IsDisposed || !item.IsCasket)
            return;

        ErrorMessage = null;

        try
        {
            var casketId = item.Id;
            if (_casketWindowService?.TryActivateExisting(casketId) == true)
                return;

            var gameDef = _gcFactory.SupportedGames.First(g => g.AppId == _appId);
            var gcService = _gcFactory.Create(gameDef);
            async Task<IReadOnlyList<InventoryItem>> LoadContentsAsync(bool forceRefresh, CancellationToken token)
                => await gcService.RequestCasketContentsAsync(item.Id, forceRefresh, token);

            var casketLabel = !string.IsNullOrWhiteSpace(item.CustomName)
                ? item.CustomName
                : item.Name;

            var vm = new CasketDetailViewModel(
                casketLabel,
                item.CustomDescription,
                [],
                _navigation,
                PricingService,
                LoadContentsAsync,
                _gcFactory.GetItemDefinitionProvider(_appId),
                SettingsService,
                _appId,
                casketId: casketId);

            vm.OnTotalPriceChanged = total =>
            {
                if (IsDisposed)
                    return;

                Dispatcher.Post(() => ApplyCasketTotalPrice(casketId, total));
            };

            if (_casketWindowService is not null)
            {
                _casketWindowService.OpenCasketWindow(casketId, vm);
            }
            else if (ShowCasketDialog is not null)
            {
                ShowCasketDialog(vm);
                _ = LoadCasketWindowContentsAsync(vm);
            }
            else
            {
                _navigation.NavigateTo(vm);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, LifecycleToken);
                await vm.LoadContentsAsync(false, linked.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                ErrorMessage = ex.Message;
        }
    }

    private static async Task LoadCasketWindowContentsAsync(CasketDetailViewModel vm)
    {
        try
        {
            await vm.LoadContentsAsync(forceRefresh: false);
        }
        catch
        {
            // Errors and cancellation are already surfaced on CasketDetailViewModel.
        }
    }

    private void ApplyCasketTotalPrice(ulong casketId, decimal total)
    {
        if (IsDisposed)
            return;

        if (total > 0)
            _knownCasketTotals[casketId] = total;
        else
            _knownCasketTotals.Remove(casketId);

        var targetItem = Items.FirstOrDefault(i => i.Id == casketId);
        if (targetItem is null)
            return;

        targetItem.CasketTotalPriceUsd = total > 0 ? total : null;
        foreach (var g in Groups.Where(g => g.IsCasketGroup && g.Items.Contains(targetItem)))
        {
            var groupSum = g.Items.Where(i => i.CasketTotalPriceUsd.HasValue).Sum(i => i.CasketTotalPriceUsd!.Value);
            g.CasketTotalPriceUsd = groupSum > 0 ? groupSum : null;
        }

        UpdateSummary();
    }

    [RelayCommand]
    private void OpenGroupDetails(InventoryGroupViewModel group)
    {
        if (group.Items.Count == 0)
            return;

        var vm = new InventoryGroupDetailViewModel(
            group.Name,
            group.Items.ToList(),
            _navigation,
            OpenCasketItemAsync,
            _casketWindowService);
        _navigation.NavigateTo(vm);
    }

    [RelayCommand]
    private void OpenPreview()
    {
        var provider = _gcFactory.GetItemDefinitionProvider(_appId);
        if (provider is null)
            return;

        var vm = new PreviewViewModel(provider, _gcFactory, _appId, _navigation);
        _navigation.NavigateTo(vm);
    }

    public async Task ResolveHoverIconsAsync(InventoryItemViewModel item, CancellationToken ct)
    {
        var provider = _gcFactory.GetItemDefinitionProvider(_appId);
        if (provider is null)
            return;

        if (InventoryItemViewModelFactory.ResolveOriginIcons(item.Origins, _iconByDefIndex, provider))
            item.Origins = item.Origins.ToList();

        var unresolvedMhns = new List<string>();

        foreach (var drop in item.ContainerDrops)
        {
            if (string.IsNullOrEmpty(drop.IconUrl) && !string.IsNullOrEmpty(drop.MarketHashName))
                unresolvedMhns.Add(drop.MarketHashName);
        }

        foreach (var origin in item.Origins)
        {
            if (string.IsNullOrEmpty(origin.IconUrl) && !string.IsNullOrEmpty(origin.Name))
                unresolvedMhns.Add(origin.Name);
        }

        if (unresolvedMhns.Count == 0)
            return;

        var gameDef = _gcFactory.SupportedGames.FirstOrDefault(g => g.AppId == _appId);
        if (gameDef is null)
            return;

        var gcService = _gcFactory.Create(gameDef);
        await gcService.FetchIconsFromMarketAsync(unresolvedMhns, ct);

        item.ContainerDrops = provider.GetContainerDrops(item.Source.DefIndex);
        if (InventoryItemViewModelFactory.ResolveOriginIcons(item.Origins, _iconByDefIndex, provider))
            item.Origins = item.Origins.ToList();
    }

    protected override async Task RunPriceFetchCoreAsync(IReadOnlyList<string> marketNames, CancellationToken ct)
    {
        SetPricingProgress(fetched: 0, failed: 0, total: marketNames.Count);
        await PricingService!.StartPriceFetchAsync(_appId, marketNames, ct);
    }

    protected override bool MatchesItemFilter(InventoryItemViewModel item, string? term, bool hasTypeFilter)
        => (!HideNonMarketable || item.IsMarketable) && base.MatchesItemFilter(item, term, hasTypeFilter);

    protected override bool MatchesGroupFilter(InventoryGroupViewModel group, string? term, bool hasTypeFilter)
        => (!HideNonMarketable || group.Items.Any(i => i.IsMarketable)) && base.MatchesGroupFilter(group, term, hasTypeFilter);

    protected override void SetFilteredItems(IReadOnlyList<InventoryItemViewModel> items)
        => FilteredItems = new ObservableCollection<InventoryItemViewModel>(items);

    protected override void SetFilteredGroups(IReadOnlyList<InventoryGroupViewModel> groups)
        => FilteredGroups = new ObservableCollection<InventoryGroupViewModel>(groups);

    protected override void UpdateSummary()
    {
        int totalItems;
        int pricedItems;
        decimal totalValue;
        int storageItems;
        decimal casketTotalValue;
        int groupedCount;

        if (IsGrouped)
        {
            totalItems = FilteredGroups.Sum(g => g.Count);
            pricedItems = FilteredGroups.Where(g => g.UnitPriceUsd.HasValue).Sum(g => g.Count);
            totalValue = FilteredGroups.Where(g => g.TotalPriceUsd.HasValue).Sum(g => g.TotalPriceUsd!.Value);
            storageItems = FilteredGroups.Where(g => g.IsCasketGroup).Sum(g => g.Items.Sum(i => i.CasketItemCount));
            casketTotalValue = FilteredGroups.Where(g => g.CasketTotalPriceUsd.HasValue).Sum(g => g.CasketTotalPriceUsd!.Value);
            groupedCount = FilteredGroups.Count;
        }
        else
        {
            totalItems = FilteredItems.Count;
            pricedItems = FilteredItems.Count(i => i.PriceUsd.HasValue);
            totalValue = FilteredItems.Where(i => i.PriceUsd.HasValue).Sum(i => i.PriceUsd!.Value);
            storageItems = FilteredItems.Where(i => i.IsCasket).Sum(i => i.CasketItemCount);
            casketTotalValue = FilteredItems.Where(i => i.CasketTotalPriceUsd.HasValue).Sum(i => i.CasketTotalPriceUsd!.Value);
            groupedCount = 0;
        }

        PriceSummary.Update(totalItems, pricedItems, totalValue, "USD", storageItems, casketTotalValue, groupedCount);
    }

    private void BuildGroups()
    {
        ViewportCoordinator.ClearActiveLoadingIndicators();

        var provider = _gcFactory.GetItemDefinitionProvider(_appId);
        _iconByDefIndex = InventoryItemViewModelFactory.BuildIconMap(_allItems);

        var itemVms = _allItems
            .Where(i => i.ContainedInCasketId == 0)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.PaintWear)
            .ThenBy(i => i.Id)
            .Select(item =>
            {
                var vm = InventoryItemViewModelFactory.CreateViewModel(item, provider, _iconByDefIndex);
                if (vm.IsCasket && _knownCasketTotals.TryGetValue(vm.Id, out var knownTotal))
                    vm.CasketTotalPriceUsd = knownTotal;
                return vm;
            })
            .ToList();

        Items = new ObservableCollection<InventoryItemViewModel>(itemVms);

        var grouped = itemVms
            .GroupBy(vm => vm.Source.GroupKey)
            .Select(g =>
            {
                var groupVm = new InventoryGroupViewModel(g);
                if (groupVm.IsCasketGroup)
                {
                    var groupSum = groupVm.Items
                        .Where(i => i.CasketTotalPriceUsd.HasValue)
                        .Sum(i => i.CasketTotalPriceUsd!.Value);
                    if (groupSum > 0)
                        groupVm.CasketTotalPriceUsd = groupSum;
                }
                return groupVm;
            })
            .OrderByDescending(g => g.Count)
            .ToList();

        Groups = new ObservableCollection<InventoryGroupViewModel>(grouped);

        PriceIndex.Rebuild(Items, Groups);
        RebuildAvailableTypes(Items);
        ApplyFilter(markAllDirty: true);
    }

    private void OnPricingProgress(PriceFetchProgress progress)
    {
        if (IsDisposed || !IsPricingRunning)
            return;

        Dispatcher.Post(() =>
        {
            if (IsDisposed || !IsPricingRunning)
                return;

            SetPricingProgress(progress.FetchedItems, progress.FailedItems, progress.TotalItems);
            StatusText = PricingStatusText;
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (PricingService is not null)
                PricingService.OnProgressChanged -= OnPricingProgress;
            ShowCasketDialog = null;
            _casketWindowService = null;
        }

        base.Dispose(disposing);
    }

    private static string GetLogDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV", "logs");
}
