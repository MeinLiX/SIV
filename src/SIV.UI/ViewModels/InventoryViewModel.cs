using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.UI.Services;
using SIV.UI.Utilities;
using System.Collections.ObjectModel;

namespace SIV.UI.ViewModels;

public partial class InventoryViewModel : ViewModelBase, IDisposable
{
    private readonly IGCServiceFactory _gcFactory;
    private readonly IPricingService _pricingService;
    private readonly INavigationService _navigation;
    private readonly ISettingsService _settingsService;
    private readonly uint _appId;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private bool _shouldAutoLoadOnActivate;
    private const string VisibleScopeId = "inventory:visible";
    private const string PrefetchScopeId = "inventory:prefetch";

    private IReadOnlyList<InventoryItem> _allItems = [];
    private Dictionary<uint, string> _iconByDefIndex = [];
    private Dictionary<string, List<InventoryItemViewModel>> _itemsByMhn = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<InventoryGroupViewModel>> _groupsByMhn = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _activeVisibleMhns = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifecycleCts = new();
    private CancellationTokenSource? _pricingCts;
    private CancellationTokenSource? _hoverPriceCts;
    private CancellationTokenSource? _rateLimitTimerCts;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _summaryThrottleCts;
    private bool _itemsFilterDirty = true;
    private bool _groupsFilterDirty = true;
    private bool _disposed;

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
    private bool _isGrouped;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _hideNonMarketable;

    [ObservableProperty]
    private SortState _sort = new();

    [ObservableProperty]
    private string _selectedTypeFilter = "All";

    [ObservableProperty]
    private PriceSummaryViewModel _priceSummary = new();

    [ObservableProperty]
    private bool _isPricingRunning;

    [ObservableProperty]
    private int _pricingProgress;

    [ObservableProperty]
    private int _pricingTotal;

    [ObservableProperty]
    private int _pricingFailed;

    [ObservableProperty]
    private bool _isRateLimited;

    [ObservableProperty]
    private string _rateLimitBannerMessage = string.Empty;

    public int PricingCompleted =>
        PricingTotal > 0 ? Math.Min(PricingTotal, PricingProgress + PricingFailed) : 0;

    public int PricingPercent =>
        PricingTotal > 0 ? (int)Math.Round(PricingCompleted * 100.0 / PricingTotal) : 0;

    public bool IsPricingIndeterminate => IsPricingRunning && PricingTotal <= 0;

    public string PricingStatusText =>
        PricingTotal > 0
            ? $"Fetching prices: {PricingCompleted} / {PricingTotal} ({PricingPercent}%)"
            : "Fetching prices...";

    public string PricingCompactStatusText =>
        PricingTotal > 0
            ? $"{PricingCompleted} / {PricingTotal} ({PricingPercent}%)"
            : "Fetching...";

    public string PricingTooltipText =>
        PricingTotal > 0
            ? $"Fetching prices ({PricingPercent}%)\n\u2713 {PricingProgress} fetched  \u2717 {PricingFailed} failed  \u23f3 {Math.Max(0, PricingTotal - PricingCompleted)} remaining"
            : string.Empty;

    [ObservableProperty]
    private bool _hasLoadedOnce;

    [ObservableProperty]
    private ObservableCollection<string> _availableTypes = ["All"];

    public override string Title => "Inventory";

    public bool ShowInitialLoadCta => !HasLoadedOnce && !IsBusy;
    public bool ShowInitialLoadingIndicator => !HasLoadedOnce && IsBusy;
    public bool ShowToolbarLoadingState => HasLoadedOnce && IsBusy;
    public bool ShowToolbarStatusText => ShowToolbarLoadingState && !string.IsNullOrWhiteSpace(StatusText);

    public InventoryViewModel(
        IGCServiceFactory gcFactory,
        IPricingService pricingService,
        INavigationService navigation,
        ISettingsService settingsService,
        uint appId,
        bool autoLoadOnActivate = false)
    {
        _gcFactory = gcFactory;
        _pricingService = pricingService;
        _navigation = navigation;
        _settingsService = settingsService;
        _appId = appId;
        _shouldAutoLoadOnActivate = autoLoadOnActivate;

        _pricingService.OnProgressChanged += OnPricingProgress;
        _pricingService.OnPriceFetched += OnSinglePriceFetched;
        _pricingService.OnRateLimitStateChanged += OnRateLimitStateChanged;
        ApplyRateLimitStatus(_pricingService.CurrentRateLimitStatus);
        Sort.PropertyChanged += (_, _) => ApplyFilter();
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HasLoadedOnce) or nameof(IsBusy))
            {
                OnPropertyChanged(nameof(ShowInitialLoadCta));
                OnPropertyChanged(nameof(ShowInitialLoadingIndicator));
                OnPropertyChanged(nameof(ShowToolbarLoadingState));
                OnPropertyChanged(nameof(ShowToolbarStatusText));
            }
            else if (e.PropertyName == nameof(StatusText))
            {
                OnPropertyChanged(nameof(ShowToolbarStatusText));
            }
        };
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
        IsBusy = true;
        StatusText = "Connecting to Game Coordinator...";
        ErrorMessage = null;

        try
        {
            var gameDef = _gcFactory.SupportedGames.First(g => g.AppId == _appId);
            var gcService = _gcFactory.Create(gameDef);

            if (!gcService.IsConnected)
                await gcService.DisconnectAsync();

            await gcService.ConnectAsync(ct);

            StatusText = "Requesting inventory...";
            _allItems = await gcService.RequestInventoryAsync(ct);

            BuildGroups();
            HasLoadedOnce = true;

            StatusText = "Loading cached prices...";
            await LoadCachedPricesAsync(ct);

            if (_settingsService.UseBulkPriceFeed)
                _ = LoadBulkPricesAsync(_lifecycleCts.Token);

            StatusText = $"Loaded {_allItems.Count} items";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled";
        }
        catch (TimeoutException)
        {
            var logPath = GetLogDirectory();
            StatusText = "Inventory request timed out";
            ErrorMessage = $"CS2 inventory loading timed out. Logs: {logPath}";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task FetchPricesAsync()
    {
        if (IsPricingRunning) return;

        IsPricingRunning = true;
        ErrorMessage = null;
        CancelAndDisposeCts(ref _pricingCts);
        var cts = new CancellationTokenSource();
        _pricingCts = cts;

        try
        {
            var marketNames = Items
                .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
                .Select(i => i.MarketHashName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            PricingProgress = 0;
            PricingFailed = 0;
            PricingTotal = marketNames.Count;
            NotifyPricingProgressProperties();

            await _pricingService.StartPriceFetchAsync(_appId, marketNames, cts.Token);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Price fetch cancelled";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsPricingRunning = false;
            OnPropertyChanged(nameof(IsPricingIndeterminate));
            if (ReferenceEquals(_pricingCts, cts))
                _pricingCts = null;
            try { cts.Dispose(); } catch { }
        }
    }

    [RelayCommand]
    private void CancelFetchPrices()
    {
        var cts = _pricingCts;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    private async Task RefreshItemPriceAsync(InventoryItemViewModel item, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(item.MarketHashName) || !item.CanFetchPrice)
            return;

        item.IsRefreshingPrice = true;
        try
        {
            var result = await _pricingService.RequestPriorityPriceAsync(
                item.MarketHashName, MarketPricePriority.Immediate, (int)_appId, forceRefresh: true, ct);
            if (result is not null)
                ApplyPriceResult(result, immediateSummary: true);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            item.IsRefreshingPrice = false;
        }
    }

    [RelayCommand]
    private async Task RefreshGroupPriceAsync(InventoryGroupViewModel group, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(group.MarketHashName) || !group.CanFetchPrice)
            return;

        group.IsRefreshingPrice = true;
        try
        {
            var result = await _pricingService.RequestPriorityPriceAsync(
                group.MarketHashName, MarketPricePriority.Immediate, (int)_appId, forceRefresh: true, ct);
            if (result is not null)
                ApplyPriceResult(result, immediateSummary: true);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            group.IsRefreshingPrice = false;
        }
    }

    public void UpdateVisibleMarketNames(
        IReadOnlyCollection<string> visibleNames,
        IReadOnlyCollection<string>? prefetchNames = null)
    {
        if (_disposed)
            return;

        var visibleSet = new HashSet<string>(
            visibleNames.Where(n => !string.IsNullOrWhiteSpace(n)),
            StringComparer.OrdinalIgnoreCase);

        // Clear loading indicator on items scrolled out of the visible viewport.
        foreach (var prev in _activeVisibleMhns)
        {
            if (!visibleSet.Contains(prev))
                SetPriceLoadingState(prev, isLoading: false);
        }

        _activeVisibleMhns = visibleSet;

        // Mark currently visible unpriced items as loading while queued.
        foreach (var name in visibleSet)
            SetPriceLoadingState(name, isLoading: true, onlyIfUnpriced: true);

        if (visibleSet.Count > 0)
            _pricingService.UpdateScope(VisibleScopeId, visibleSet, MarketPricePriority.Visible, (int)_appId);
        else
            _pricingService.CancelScope(VisibleScopeId);

        if (prefetchNames is { Count: > 0 })
        {
            var prefetchList = prefetchNames
                .Where(n => !string.IsNullOrWhiteSpace(n) && !visibleSet.Contains(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (prefetchList.Count > 0)
                _pricingService.UpdateScope(PrefetchScopeId, prefetchList, MarketPricePriority.Prefetch, (int)_appId);
            else
                _pricingService.CancelScope(PrefetchScopeId);
        }
        else
        {
            _pricingService.CancelScope(PrefetchScopeId);
        }
    }

    public void CancelViewportPricing()
    {
        foreach (var prev in _activeVisibleMhns)
            SetPriceLoadingState(prev, isLoading: false);
        _activeVisibleMhns.Clear();

        CancelHoverPrice();
        _pricingService.CancelScope(VisibleScopeId);
        _pricingService.CancelScope(PrefetchScopeId);
    }

    public void RequestHoverPrice(InventoryItemViewModel item)
    {
        if (_disposed || !item.CanFetchPrice || string.IsNullOrEmpty(item.MarketHashName))
            return;

        CancelAndDisposeCts(ref _hoverPriceCts);
        var cts = new CancellationTokenSource();
        _hoverPriceCts = cts;
        _ = RequestHoverPriceCoreAsync(item.MarketHashName, cts);
    }

    public void CancelHoverPrice()
    {
        CancelAndDisposeCts(ref _hoverPriceCts);
    }

    private async Task RequestHoverPriceCoreAsync(string marketHashName, CancellationTokenSource cts)
    {
        try
        {
            // Short dwell debounce so sweeping pointer across rows doesn't burst Immediate fetches.
            await Task.Delay(120, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
                return;

            SetPriceLoadingState(marketHashName, isLoading: true, onlyIfUnpriced: true);
            var result = await _pricingService.RequestPriorityPriceAsync(
                marketHashName, MarketPricePriority.Immediate, (int)_appId, forceRefresh: false, cts.Token);

            if (_disposed || cts.IsCancellationRequested)
                return;

            if (result is not null)
                ApplyPriceResult(result, immediateSummary: true);
            else
                SetPriceLoadingState(marketHashName, isLoading: false);
        }
        catch (OperationCanceledException)
        {
            if (!_activeVisibleMhns.Contains(marketHashName))
                SetPriceLoadingState(marketHashName, isLoading: false);
        }
        catch
        {
            SetPriceLoadingState(marketHashName, isLoading: false);
        }
    }

    private void SetPriceLoadingState(string marketHashName, bool isLoading, bool onlyIfUnpriced = false)
    {
        if (_itemsByMhn.TryGetValue(marketHashName, out var matchedItems))
        {
            foreach (var item in matchedItems)
            {
                if (!item.CanFetchPrice) continue;
                if (onlyIfUnpriced && (item.PriceUsd.HasValue || item.IsPriceUnavailable)) continue;
                item.IsPriceLoading = isLoading;
            }
        }

        if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
        {
            foreach (var group in matchedGroups)
            {
                if (!group.CanFetchPrice) continue;
                if (onlyIfUnpriced && (group.UnitPriceUsd.HasValue || group.IsPriceUnavailable)) continue;
                group.IsPriceLoading = isLoading;
            }
        }
    }

    private void ApplyPriceResult(PriceResult result, bool immediateSummary = true)
    {
        if (PropagatePriceResult(result))
        {
            if (immediateSummary)
                UpdateSummary();
            else
                ScheduleSummaryUpdate();
        }
    }

    private bool PropagatePriceResult(PriceResult result)
    {
        var marketHashName = result.MarketHashName;
        if (string.IsNullOrEmpty(marketHashName))
            return false;

        var summaryAffected = false;

        if (result.PriceUSD is { } price)
        {
            if (_itemsByMhn.TryGetValue(marketHashName, out var matchedItems))
            {
                foreach (var item in matchedItems)
                {
                    item.PriceUsd = price;
                    item.PriceUpdatedAt = result.UpdatedAt;
                    item.IsPriceUnavailable = false;
                    item.IsPriceLoading = false;
                }
                summaryAffected = true;
            }

            if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
            {
                foreach (var group in matchedGroups)
                    group.UpdatePrice(price, result.UpdatedAt, isUnavailable: false);
                summaryAffected = true;
            }
        }
        else if (result.IsUnavailable)
        {
            if (_itemsByMhn.TryGetValue(marketHashName, out var matchedItems))
            {
                foreach (var item in matchedItems)
                {
                    if (!item.PriceUsd.HasValue)
                        item.IsPriceUnavailable = true;
                    item.IsPriceLoading = false;
                }
            }

            if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
            {
                foreach (var group in matchedGroups)
                {
                    if (!group.UnitPriceUsd.HasValue)
                        group.UpdatePrice(null, result.UpdatedAt, isUnavailable: true);
                    else
                        group.IsPriceLoading = false;
                }
            }
        }
        else
        {
            SetPriceLoadingState(marketHashName, isLoading: false);
        }

        return summaryAffected;
    }

    [RelayCommand]
    private async Task OpenCasketAsync(InventoryGroupViewModel group, CancellationToken ct)
    {
        var caskets = group.Items.Where(i => i.IsCasket).ToList();
        if (caskets.Count == 0) return;

        if (caskets.Count == 1)
        {
            await OpenCasketItemAsync(caskets[0], ct);
            return;
        }

        OpenGroupDetails(group);
    }

    [RelayCommand]
    private async Task OpenCasketItemAsync(InventoryItemViewModel item, CancellationToken ct)
    {
        if (!item.IsCasket) return;

        ErrorMessage = null;

        try
        {
            var gameDef = _gcFactory.SupportedGames.First(g => g.AppId == _appId);
            var gcService = _gcFactory.Create(gameDef);
            async Task<IReadOnlyList<InventoryItem>> LoadContentsAsync(bool forceRefresh, CancellationToken token)
                => await gcService.RequestCasketContentsAsync(item.Id, forceRefresh, token);

            var casketLabel = !string.IsNullOrWhiteSpace(item.CustomName)
                ? item.CustomName
                : item.Name;
            var vm = new CasketDetailViewModel(casketLabel, item.CustomDescription, [], _navigation, _pricingService, LoadContentsAsync,
                _gcFactory.GetItemDefinitionProvider(_appId), _settingsService, _appId, casketId: item.Id);

            vm.OnTotalPriceChanged = total =>
            {
                if (_disposed) return;
                item.CasketTotalPriceUsd = total > 0 ? total : null;
                foreach (var g in Groups.Where(g => g.IsCasketGroup && g.Items.Contains(item)))
                {
                    var groupSum = g.Items.Where(i => i.CasketTotalPriceUsd.HasValue).Sum(i => i.CasketTotalPriceUsd!.Value);
                    g.CasketTotalPriceUsd = groupSum > 0 ? groupSum : null;
                }
                UpdateSummary();
            };

            if (ShowCasketDialog is not null)
                ShowCasketDialog(vm);
            else
                _navigation.NavigateTo(vm);

            await vm.LoadContentsAsync(false, ct);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenMarketListing(string? marketHashName)
    {
        SteamMarketUrl.Open(_appId, marketHashName ?? string.Empty, _settingsService.OpenLinkIn);
    }

    public string MarketLinkTooltip => SteamMarketUrl.GetTooltip(_settingsService.OpenLinkIn);

    public void RefreshSettingsBindings()
    {
        OnPropertyChanged(nameof(MarketLinkTooltip));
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
            OpenCasketItemAsync);
        _navigation.NavigateTo(vm);
    }

    [RelayCommand]
    private void ToggleSort(string fieldName)
    {
        if (Enum.TryParse<SortField>(fieldName, out var field))
            Sort.Toggle(field);
    }

    [RelayCommand]
    private void ToggleSortDirection() => Sort.ToggleDirection();

    [RelayCommand]
    private void OpenPreview()
    {
        var provider = _gcFactory.GetItemDefinitionProvider(_appId);
        if (provider is null)
            return;

        var vm = new PreviewViewModel(provider, _gcFactory, _appId, _navigation);
        _navigation.NavigateTo(vm);
    }

    partial void OnSearchTextChanged(string value) => ScheduleDebouncedFilter();
    partial void OnIsGroupedChanged(bool value) => ApplyFilter(rebuildInactive: false);
    partial void OnHideNonMarketableChanged(bool value) => ApplyFilter(markAllDirty: true);
    partial void OnSelectedTypeFilterChanged(string value) => ApplyFilter(markAllDirty: true);

    private void ScheduleDebouncedFilter()
    {
        _itemsFilterDirty = true;
        _groupsFilterDirty = true;

        if (_uiContext is null)
        {
            ApplyFilter();
            return;
        }

        CancelAndDisposeCts(ref _searchDebounceCts);
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = RunDebouncedFilterAsync(cts);
    }

    private async Task RunDebouncedFilterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(150, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
                return;

            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task ResolveHoverIconsAsync(InventoryItemViewModel item, CancellationToken ct)
    {
        var provider = _gcFactory.GetItemDefinitionProvider(_appId);
        if (provider is null)
            return;

        ResolveOriginIcons(item.Origins, _iconByDefIndex, provider);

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
        ResolveOriginIcons(item.Origins, _iconByDefIndex, provider);
    }

    private void BuildGroups()
    {
        var provider = _gcFactory.GetItemDefinitionProvider(_appId);
        _iconByDefIndex = BuildIconMap(_allItems);

        InventoryItemViewModel CreateVm(InventoryItem item)
            => CreateViewModel(item, provider, _iconByDefIndex);

        var itemVms = _allItems
            .Where(i => i.ContainedInCasketId == 0)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.PaintWear)
            .ThenBy(i => i.Id)
            .Select(CreateVm)
            .ToList();

        Items = new ObservableCollection<InventoryItemViewModel>(itemVms);

        var grouped = itemVms
            .GroupBy(vm => vm.Source.GroupKey)
            .Select(g => new InventoryGroupViewModel(g))
            .OrderByDescending(g => g.Count)
            .ToList();

        Groups = new ObservableCollection<InventoryGroupViewModel>(grouped);

        RebuildPriceIndexes();

        var types = Items
            .Select(i => i.BaseName)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();
        AvailableTypes = new ObservableCollection<string>(["All", .. types]);
        if (!AvailableTypes.Contains(SelectedTypeFilter))
            SelectedTypeFilter = "All";

        ApplyFilter(markAllDirty: true);
    }

    private void RebuildPriceIndexes()
    {
        var itemsMap = new Dictionary<string, List<InventoryItemViewModel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Items)
        {
            if (string.IsNullOrEmpty(item.MarketHashName)) continue;
            if (!itemsMap.TryGetValue(item.MarketHashName, out var list))
            {
                list = [];
                itemsMap[item.MarketHashName] = list;
            }
            list.Add(item);
        }
        _itemsByMhn = itemsMap;

        var groupsMap = new Dictionary<string, List<InventoryGroupViewModel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in Groups)
        {
            if (string.IsNullOrEmpty(group.MarketHashName)) continue;
            if (!groupsMap.TryGetValue(group.MarketHashName, out var list))
            {
                list = [];
                groupsMap[group.MarketHashName] = list;
            }
            list.Add(group);
        }
        _groupsByMhn = groupsMap;
    }

    private void ApplyFilter(bool markAllDirty = true, bool rebuildInactive = false)
    {
        if (markAllDirty)
        {
            _itemsFilterDirty = true;
            _groupsFilterDirty = true;
        }

        var term = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        var hasTypeFilter = SelectedTypeFilter != "All" && !string.IsNullOrEmpty(SelectedTypeFilter);

        if ((IsGrouped && _groupsFilterDirty) || rebuildInactive)
        {
            IEnumerable<InventoryGroupViewModel> filteredGroups = Groups;
            if (HideNonMarketable)
                filteredGroups = filteredGroups.Where(g => g.Items.Any(i => i.IsMarketable));
            if (hasTypeFilter)
                filteredGroups = filteredGroups.Where(g =>
                    g.Items.Any(i => i.BaseName.Equals(SelectedTypeFilter, StringComparison.OrdinalIgnoreCase)));
            if (term is not null)
                filteredGroups = filteredGroups.Where(g =>
                    g.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || g.MarketHashName.Contains(term, StringComparison.OrdinalIgnoreCase));

            FilteredGroups = new ObservableCollection<InventoryGroupViewModel>(SortHelper.SortGroups(filteredGroups, Sort));
            _groupsFilterDirty = false;
        }

        if ((!IsGrouped && _itemsFilterDirty) || rebuildInactive)
        {
            IEnumerable<InventoryItemViewModel> filteredItems = Items;
            if (HideNonMarketable)
                filteredItems = filteredItems.Where(i => i.IsMarketable);
            if (hasTypeFilter)
                filteredItems = filteredItems.Where(i =>
                    i.BaseName.Equals(SelectedTypeFilter, StringComparison.OrdinalIgnoreCase));
            if (term is not null)
                filteredItems = filteredItems.Where(i =>
                    i.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || i.MarketHashName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || i.TechnicalSummary.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || i.StickersSummary.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || i.KeychainSummary.Contains(term, StringComparison.OrdinalIgnoreCase));

            FilteredItems = new ObservableCollection<InventoryItemViewModel>(SortHelper.SortItems(filteredItems, Sort));
            _itemsFilterDirty = false;
        }

        UpdateSummary();
    }

    private void ScheduleSummaryUpdate()
    {
        if (_uiContext is null)
        {
            UpdateSummary();
            return;
        }

        if (_summaryThrottleCts is not null)
            return;

        var cts = new CancellationTokenSource();
        _summaryThrottleCts = cts;
        _ = RunThrottledSummaryAsync(cts);
    }

    private async Task RunThrottledSummaryAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(150, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
                return;

            _summaryThrottleCts = null;
            cts.Dispose();
            UpdateSummary();
        }
        catch (OperationCanceledException)
        {
        }
    }



    private void ApplyPrices(IEnumerable<PriceResult> prices)
    {
        var anySummaryChange = false;
        foreach (var result in prices)
        {
            if (PropagatePriceResult(result))
                anySummaryChange = true;
        }

        if (anySummaryChange)
            UpdateSummary();
    }

    private async Task LoadCachedPricesAsync(CancellationToken ct)
    {
        var names = Items
            .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
            .Select(i => i.MarketHashName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count == 0) return;

        var cached = await _pricingService.GetCachedPricesAsync(names, (int)_appId, includeStale: true, ct);
        if (_disposed || cached.Count == 0) return;

        ApplyPrices(cached.Values);
    }

    private async Task LoadBulkPricesAsync(CancellationToken ct)
    {
        try
        {
            var names = Items
                .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
                .Select(i => i.MarketHashName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (names.Count == 0) return;

            var loaded = await _pricingService.EnsureBulkPricesLoadedAsync((int)_appId, names, ct);
            if (_disposed || ct.IsCancellationRequested || loaded <= 0)
                return;

            var cached = await _pricingService.GetCachedPricesAsync(names, (int)_appId, includeStale: true, ct);
            if (_disposed || ct.IsCancellationRequested || cached.Count == 0)
                return;

            void ApplyOnUi()
            {
                if (!_disposed)
                    ApplyPrices(cached.Values);
            }

            if (_uiContext is not null && _uiContext != SynchronizationContext.Current)
                _uiContext.Post(_ => ApplyOnUi(), null);
            else
                ApplyOnUi();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Bulk feed is optional; fail-safe to live lazy pricing
        }
    }

    private void UpdateSummary()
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

    private void OnPricingProgress(PriceFetchProgress progress)
    {
        if (_disposed) return;

        if (_uiContext is not null && _uiContext != SynchronizationContext.Current)
            _uiContext.Post(_ => { if (!_disposed) ApplyPricingProgress(progress); }, null);
        else
            ApplyPricingProgress(progress);
    }

    private void OnSinglePriceFetched(PriceResult result)
    {
        if (_disposed)
            return;

        if (_uiContext is not null && _uiContext != SynchronizationContext.Current)
            _uiContext.Post(_ => { if (!_disposed) ApplyPriceResult(result, immediateSummary: false); }, null);
        else
            ApplyPriceResult(result, immediateSummary: false);
    }

    private void OnRateLimitStateChanged(RateLimitStatus status)
    {
        if (_disposed)
            return;

        if (_uiContext is not null && _uiContext != SynchronizationContext.Current)
            _uiContext.Post(_ => { if (!_disposed) ApplyRateLimitStatus(status); }, null);
        else
            ApplyRateLimitStatus(status);
    }

    private void ApplyRateLimitStatus(RateLimitStatus status)
    {
        CancelAndDisposeCts(ref _rateLimitTimerCts);

        if (!status.IsRateLimited)
        {
            IsRateLimited = false;
            RateLimitBannerMessage = string.Empty;
            return;
        }

        IsRateLimited = true;
        RateLimitBannerMessage = FormatRateLimitMessage(status);

        if (status.CooldownUntilUtc is { } untilUtc && untilUtc > DateTime.UtcNow && _uiContext is not null)
        {
            var cts = new CancellationTokenSource();
            _rateLimitTimerCts = cts;
            _ = RunRateLimitCountdownAsync(status, cts);
        }
    }

    private async Task RunRateLimitCountdownAsync(RateLimitStatus status, CancellationTokenSource cts)
    {
        try
        {
            while (!_disposed && !cts.IsCancellationRequested && status.CooldownUntilUtc is { } untilUtc)
            {
                var remaining = untilUtc - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    IsRateLimited = false;
                    RateLimitBannerMessage = string.Empty;
                    return;
                }

                RateLimitBannerMessage = FormatRateLimitMessage(status);
                await Task.Delay(1000, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal static string FormatRateLimitMessage(RateLimitStatus status)
    {
        if (status.CooldownUntilUtc is { } untilUtc)
        {
            var seconds = (int)Math.Ceiling((untilUtc - DateTime.UtcNow).TotalSeconds);
            if (seconds > 0)
                return $"Steam Market rate limit reached — pausing requests for {seconds}s";
        }

        return string.IsNullOrWhiteSpace(status.Message)
            ? "Steam Market rate limit reached — requests temporarily paused"
            : status.Message;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelViewportPricing();
        _pricingService.OnProgressChanged -= OnPricingProgress;
        _pricingService.OnPriceFetched -= OnSinglePriceFetched;
        _pricingService.OnRateLimitStateChanged -= OnRateLimitStateChanged;
        ShowCasketDialog = null;

        try { _lifecycleCts.Cancel(); } catch { }
        _lifecycleCts.Dispose();
        CancelAndDisposeCts(ref _pricingCts);
        CancelAndDisposeCts(ref _hoverPriceCts);
        CancelAndDisposeCts(ref _rateLimitTimerCts);
        CancelAndDisposeCts(ref _searchDebounceCts);
        CancelAndDisposeCts(ref _summaryThrottleCts);
    }

    private static void CancelAndDisposeCts(ref CancellationTokenSource? ctsField)
    {
        var cts = ctsField;
        ctsField = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private void ApplyPricingProgress(PriceFetchProgress progress)
    {
        PricingProgress = progress.FetchedItems;
        PricingTotal = progress.TotalItems;
        PricingFailed = progress.FailedItems;
        NotifyPricingProgressProperties();
        StatusText = PricingStatusText;
    }

    private void NotifyPricingProgressProperties()
    {
        OnPropertyChanged(nameof(PricingCompleted));
        OnPropertyChanged(nameof(PricingPercent));
        OnPropertyChanged(nameof(IsPricingIndeterminate));
        OnPropertyChanged(nameof(PricingStatusText));
        OnPropertyChanged(nameof(PricingCompactStatusText));
        OnPropertyChanged(nameof(PricingTooltipText));
    }

    private static string GetLogDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV", "logs");

    internal static Dictionary<uint, string> BuildIconMap(IEnumerable<InventoryItem> items)
    {
        var map = new Dictionary<uint, string>();
        foreach (var item in items)
        {
            if (!string.IsNullOrEmpty(item.IconUrl) && !map.ContainsKey(item.DefIndex))
                map[item.DefIndex] = item.IconUrl;
        }
        return map;
    }

    internal static InventoryItemViewModel CreateViewModel(
        InventoryItem item, IItemDefinitionProvider? provider, Dictionary<uint, string> iconByDefIndex)
    {
        var vm = new InventoryItemViewModel(item);
        if (provider is not null)
            PopulateItemMetadata(vm, item, provider, iconByDefIndex);
        return vm;
    }

    internal static void ResolveOriginIcons(IReadOnlyList<ItemOriginInfo> origins, Dictionary<uint, string> iconByDefIndex, IItemDefinitionProvider? provider = null)
    {
        foreach (var origin in origins)
        {
            if (!string.IsNullOrEmpty(origin.IconUrl))
                continue;

            if (origin.DefIndex > 0 && iconByDefIndex.TryGetValue((uint)origin.DefIndex, out var url))
            {
                origin.IconUrl = url;
                continue;
            }

            if (provider is not null && !string.IsNullOrEmpty(origin.Name))
            {
                var hash = provider.ResolveIconHash(origin.Name);
                if (!string.IsNullOrEmpty(hash))
                {
                    origin.IconUrl = hash;
                    continue;
                }
            }

            if (origin.DefIndex > 0 && provider is not null)
                origin.IconUrl = provider.GetItemIconPath((uint)origin.DefIndex, 0) ?? string.Empty;
        }
    }

    internal static void PopulateStickerCards(InventoryItemViewModel vm, InventoryItem item, IItemDefinitionProvider provider)
    {
        var cards = new List<StickerCardInfo>();
        foreach (var s in item.Stickers)
        {
            cards.Add(new StickerCardInfo
            {
                Name = s.Name,
                IconUrl = provider.GetStickerIconUrl(s.StickerId),
                Wear = s.Wear
            });
        }
        if (item.Keychain is not null)
        {
            cards.Add(new StickerCardInfo
            {
                Name = item.Keychain.Name,
                IconUrl = provider.GetKeychainIconUrl(item.Keychain.KeychainId),
                IsKeychain = true
            });
        }
        if (cards.Count > 0)
            vm.StickerCards = cards;
    }

    internal static void PopulateItemMetadata(
        InventoryItemViewModel vm,
        InventoryItem item,
        IItemDefinitionProvider provider,
        Dictionary<uint, string> iconByDefIndex)
    {
        vm.Origins = provider.GetItemOrigins(item.PaintIndex, item.DefIndex, item.Stickers.Count > 0 ? item.Stickers[0].StickerId : 0);
        ResolveOriginIcons(vm.Origins, iconByDefIndex, provider);
        PopulateStickerCards(vm, item, provider);
        vm.ContainerDrops = provider.GetContainerDrops(item.DefIndex);
    }
}
