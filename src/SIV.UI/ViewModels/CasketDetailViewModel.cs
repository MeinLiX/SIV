using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.UI.Services;
using SIV.UI.Utilities;
using System.Collections.ObjectModel;

namespace SIV.UI.ViewModels;

public partial class CasketDetailViewModel : ViewModelBase, IDisposable
{
    private readonly INavigationService _navigation;
    private readonly IPricingService? _pricingService;
    private readonly IItemDefinitionProvider? _itemDefs;
    private readonly ISettingsService? _settingsService;
    private readonly Func<bool, CancellationToken, Task<IReadOnlyList<InventoryItem>>>? _reloadContentsAsync;
    private readonly uint _appId;
    private readonly string _visibleScopeId;
    private readonly string _prefetchScopeId;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private readonly CancellationTokenSource _lifecycleCts = new();
    private List<InventoryItemViewModel> _allItems = [];
    private List<InventoryGroupViewModel> _allGroups = [];
    private Dictionary<string, List<InventoryItemViewModel>> _itemsByMhn = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<InventoryGroupViewModel>> _groupsByMhn = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _activeVisibleMhns = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _pricingCts;
    private CancellationTokenSource? _rateLimitTimerCts;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _summaryThrottleCts;
    private bool _itemsFilterDirty = true;
    private bool _groupsFilterDirty = true;
    private bool _disposed;

    [ObservableProperty]
    private string _casketName = string.Empty;

    [ObservableProperty]
    private string _casketDescription = string.Empty;

    [ObservableProperty]
    private ObservableCollection<InventoryItemViewModel> _items = [];

    [ObservableProperty]
    private ObservableCollection<InventoryGroupViewModel> _groups = [];

    [ObservableProperty]
    private bool _isGrouped = true;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private SortState _sort = new();

    [ObservableProperty]
    private string _selectedTypeFilter = "All";

    [ObservableProperty]
    private int _totalItemCount;

    [ObservableProperty]
    private PriceSummaryViewModel _priceSummary = new();

    public Action<decimal>? OnTotalPriceChanged { get; set; }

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
    private bool _isRefreshingStorage;

    [ObservableProperty]
    private ObservableCollection<string> _availableTypes = ["All"];

    public bool ShowLoadingOverlay => IsBusy;
    public bool HasCasketDescription => !string.IsNullOrWhiteSpace(CasketDescription);

    public override string Title => $"Casket: {CasketName}";

    public CasketDetailViewModel(
        string casketName,
        string? casketDescription,
        IReadOnlyList<InventoryItem>? contents,
        INavigationService navigation,
        IPricingService? pricingService = null,
        Func<bool, CancellationToken, Task<IReadOnlyList<InventoryItem>>>? reloadContentsAsync = null,
        IItemDefinitionProvider? itemDefs = null,
        ISettingsService? settingsService = null,
        uint appId = 0,
        ulong casketId = 0)
    {
        _navigation = navigation;
        _pricingService = pricingService;
        _itemDefs = itemDefs;
        _settingsService = settingsService;
        _reloadContentsAsync = reloadContentsAsync;
        _appId = appId;
        var scopeKey = casketId > 0 ? casketId.ToString() : Guid.NewGuid().ToString("N")[..8];
        _visibleScopeId = $"casket:{scopeKey}:visible";
        _prefetchScopeId = $"casket:{scopeKey}:prefetch";
        CasketName = casketName;
        CasketDescription = casketDescription ?? string.Empty;

        if (_pricingService is not null)
        {
            _pricingService.OnPriceFetched += OnSinglePriceFetched;
            _pricingService.OnRateLimitStateChanged += OnRateLimitStateChanged;
            ApplyRateLimitStatus(_pricingService.CurrentRateLimitStatus);
        }

        Sort.PropertyChanged += (_, _) => ApplyFilter();
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IsBusy))
                OnPropertyChanged(nameof(ShowLoadingOverlay));
            else if (e.PropertyName == nameof(CasketDescription))
                OnPropertyChanged(nameof(HasCasketDescription));
        };
        SetContents(contents ?? []);

        if (_pricingService is not null && _allItems.Count > 0)
            _ = LoadCachedPricesSafeAsync();
    }

    private async Task LoadCachedPricesSafeAsync()
    {
        try
        {
            await LoadCachedPricesAsync(_lifecycleCts.Token);
            if (!_disposed && _settingsService?.UseBulkPriceFeed == true)
                _ = LoadBulkPricesAsync(_lifecycleCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            if (_uiContext is not null && _uiContext != SynchronizationContext.Current)
                _uiContext.Post(_ => { if (!_disposed) ErrorMessage = ex.Message; }, null);
            else
                ErrorMessage = ex.Message;
        }
    }

    private async Task LoadCachedPricesAsync(CancellationToken ct = default)
    {
        var names = _allItems
            .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
            .Select(i => i.MarketHashName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count == 0 || _pricingService is null) return;

        var effectiveAppId = _appId > 0 ? (int)_appId : 730;
        var cached = await _pricingService.GetCachedPricesAsync(names, effectiveAppId, includeStale: true, ct);
        if (_disposed || cached.Count == 0) return;

        var applied = false;
        foreach (var result in cached.Values)
        {
            if (PropagatePriceResult(result))
                applied = true;
        }

        if (applied)
            UpdateSummary();
    }

    private async Task LoadBulkPricesAsync(CancellationToken ct)
    {
        try
        {
            if (_pricingService is null) return;

            var names = _allItems
                .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
                .Select(i => i.MarketHashName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (names.Count == 0) return;

            var effectiveAppId = _appId > 0 ? (int)_appId : 730;
            var loaded = await _pricingService.EnsureBulkPricesLoadedAsync(effectiveAppId, names, ct);
            if (_disposed || ct.IsCancellationRequested || loaded <= 0)
                return;

            var cached = await _pricingService.GetCachedPricesAsync(names, effectiveAppId, includeStale: true, ct);
            if (_disposed || ct.IsCancellationRequested || cached.Count == 0)
                return;

            void ApplyOnUi()
            {
                if (_disposed) return;
                var applied = false;
                foreach (var result in cached.Values)
                {
                    if (PropagatePriceResult(result))
                        applied = true;
                }
                if (applied)
                    UpdateSummary();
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

    [RelayCommand]
    private void OpenMarketListing(string? marketHashName)
    {
        SteamMarketUrl.Open(_appId, marketHashName ?? string.Empty, _settingsService?.OpenLinkIn ?? Domain.Enums.OpenLinkIn.Browser);
    }

    public string MarketLinkTooltip => SteamMarketUrl.GetTooltip(_settingsService?.OpenLinkIn ?? Domain.Enums.OpenLinkIn.Browser);

    public void RefreshSettingsBindings()
    {
        OnPropertyChanged(nameof(MarketLinkTooltip));
    }

    [RelayCommand]
    private void ToggleSort(string fieldName)
    {
        if (Enum.TryParse<SortField>(fieldName, out var field))
            Sort.Toggle(field);
    }

    [RelayCommand]
    private void ToggleSortDirection() => Sort.ToggleDirection();

    partial void OnSearchTextChanged(string value) => ScheduleDebouncedFilter();
    partial void OnIsGroupedChanged(bool value) => ApplyFilter(markAllDirty: false);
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

    private void ApplyFilter(bool markAllDirty = true)
    {
        if (markAllDirty)
        {
            _itemsFilterDirty = true;
            _groupsFilterDirty = true;
        }

        var term = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        var hasTypeFilter = SelectedTypeFilter != "All" && !string.IsNullOrEmpty(SelectedTypeFilter);

        if (IsGrouped && _groupsFilterDirty)
        {
            IEnumerable<InventoryGroupViewModel> filteredGroups = _allGroups;
            if (hasTypeFilter)
                filteredGroups = filteredGroups.Where(g =>
                    g.Items.Any(i => i.BaseName.Equals(SelectedTypeFilter, StringComparison.OrdinalIgnoreCase)));
            if (term is not null)
                filteredGroups = filteredGroups.Where(g =>
                    g.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || g.MarketHashName.Contains(term, StringComparison.OrdinalIgnoreCase));

            Groups = new ObservableCollection<InventoryGroupViewModel>(SortHelper.SortGroups(filteredGroups, Sort));
            _groupsFilterDirty = false;
        }
        else if (!IsGrouped && _itemsFilterDirty)
        {
            IEnumerable<InventoryItemViewModel> filteredItems = _allItems;
            if (hasTypeFilter)
                filteredItems = filteredItems.Where(i =>
                    i.BaseName.Equals(SelectedTypeFilter, StringComparison.OrdinalIgnoreCase));
            if (term is not null)
                filteredItems = filteredItems.Where(i =>
                    i.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || i.MarketHashName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || i.BaseName.Contains(term, StringComparison.OrdinalIgnoreCase));

            Items = new ObservableCollection<InventoryItemViewModel>(SortHelper.SortItems(filteredItems, Sort));
            _itemsFilterDirty = false;
        }

        UpdateSummary();
    }

    [RelayCommand]
    private async Task FetchPricesAsync()
    {
        if (_pricingService is null || IsPricingRunning) return;

        IsPricingRunning = true;
        ErrorMessage = null;
        CancelAndDisposeCts(ref _pricingCts);
        var cts = new CancellationTokenSource();
        _pricingCts = cts;
        var ct = cts.Token;

        try
        {
            var marketNames = _allItems
                .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
                .Select(i => i.MarketHashName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (marketNames.Count == 0)
                return;

            var effectiveAppId = _appId > 0 ? (int)_appId : 730;

            if (_settingsService?.UseBulkPriceFeed == true)
            {
                await _pricingService.EnsureBulkPricesLoadedAsync(effectiveAppId, marketNames, ct);
                await LoadCachedPricesAsync(ct);
            }

            var freshMap = await _pricingService.GetCachedPricesAsync(marketNames, effectiveAppId, includeStale: false, ct);
            var liveFreshNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fetched = 0;
            var failed = 0;
            foreach (var (name, result) in freshMap)
            {
                if (string.Equals(result.Source, "csgotrader_steam", StringComparison.OrdinalIgnoreCase))
                    continue;

                liveFreshNames.Add(name);
                if (result.PriceUSD.HasValue)
                    fetched++;
                else if (result.IsUnavailable)
                    failed++;
            }

            var pending = marketNames.Where(n => !liveFreshNames.Contains(n)).ToList();
            if (pending.Count == 0)
            {
                fetched = 0;
                failed = 0;
                pending = marketNames;
            }

            PricingTotal = marketNames.Count;
            PricingProgress = fetched;
            PricingFailed = failed;
            NotifyPricingProgressProperties();

            // Dispatch through the unified deduplicating scheduler at Background priority
            // so visible casket viewport items (Visible) and hover items (Immediate) preempt.
            var tasks = pending.Select(async name =>
            {
                var result = await _pricingService.RequestPriorityPriceAsync(
                    name, MarketPricePriority.Background, effectiveAppId, forceRefresh: true, ct);

                if (result?.PriceUSD is not null)
                    Interlocked.Increment(ref fetched);
                else
                    Interlocked.Increment(ref failed);

                void ReportOnUi()
                {
                    if (_disposed) return;
                    if (result is not null)
                        ApplyPriceResult(result, immediateSummary: false);
                    PricingProgress = Volatile.Read(ref fetched);
                    PricingFailed = Volatile.Read(ref failed);
                    NotifyPricingProgressProperties();
                }

                if (_uiContext is not null && _uiContext != SynchronizationContext.Current)
                    _uiContext.Post(_ => ReportOnUi(), null);
                else
                    ReportOnUi();
            });

            await Task.WhenAll(tasks);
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

    private void NotifyPricingProgressProperties()
    {
        OnPropertyChanged(nameof(PricingCompleted));
        OnPropertyChanged(nameof(PricingPercent));
        OnPropertyChanged(nameof(IsPricingIndeterminate));
        OnPropertyChanged(nameof(PricingStatusText));
        OnPropertyChanged(nameof(PricingCompactStatusText));
        OnPropertyChanged(nameof(PricingTooltipText));
    }

    [RelayCommand]
    private void CancelFetchPrices()
    {
        var cts = _pricingCts;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    private async Task RefreshGroupPriceAsync(InventoryGroupViewModel group, CancellationToken ct)
    {
        if (_pricingService is null || string.IsNullOrEmpty(group.MarketHashName) || !group.CanFetchPrice)
            return;

        group.IsRefreshingPrice = true;
        try
        {
            var effectiveAppId = _appId > 0 ? (int)_appId : 730;
            var result = await _pricingService.RequestPriorityPriceAsync(
                group.MarketHashName, MarketPricePriority.Immediate, effectiveAppId, forceRefresh: true, ct);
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

    [RelayCommand]
    private async Task RefreshItemPriceAsync(InventoryItemViewModel item, CancellationToken ct)
    {
        if (_pricingService is null || string.IsNullOrEmpty(item.MarketHashName) || !item.CanFetchPrice)
            return;

        item.IsRefreshingPrice = true;
        try
        {
            var effectiveAppId = _appId > 0 ? (int)_appId : 730;
            var result = await _pricingService.RequestPriorityPriceAsync(
                item.MarketHashName, MarketPricePriority.Immediate, effectiveAppId, forceRefresh: true, ct);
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

    public void UpdateVisibleMarketNames(
        IReadOnlyCollection<string> visibleNames,
        IReadOnlyCollection<string>? prefetchNames = null)
    {
        if (_disposed || _pricingService is null)
            return;

        var visibleSet = new HashSet<string>(
            visibleNames.Where(n => !string.IsNullOrWhiteSpace(n)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var prev in _activeVisibleMhns)
        {
            if (!visibleSet.Contains(prev))
                SetPriceLoadingState(prev, isLoading: false);
        }

        _activeVisibleMhns = visibleSet;

        foreach (var name in visibleSet)
            SetPriceLoadingState(name, isLoading: true, onlyIfUnpriced: true);

        var effectiveAppId = _appId > 0 ? (int)_appId : 730;

        if (visibleSet.Count > 0)
            _pricingService.UpdateScope(_visibleScopeId, visibleSet, MarketPricePriority.Visible, effectiveAppId);
        else
            _pricingService.CancelScope(_visibleScopeId);

        if (prefetchNames is { Count: > 0 })
        {
            var prefetchList = prefetchNames
                .Where(n => !string.IsNullOrWhiteSpace(n) && !visibleSet.Contains(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (prefetchList.Count > 0)
                _pricingService.UpdateScope(_prefetchScopeId, prefetchList, MarketPricePriority.Prefetch, effectiveAppId);
            else
                _pricingService.CancelScope(_prefetchScopeId);
        }
        else
        {
            _pricingService.CancelScope(_prefetchScopeId);
        }
    }

    public void CancelViewportPricing()
    {
        foreach (var prev in _activeVisibleMhns)
            SetPriceLoadingState(prev, isLoading: false);
        _activeVisibleMhns.Clear();

        _pricingService?.CancelScope(_visibleScopeId);
        _pricingService?.CancelScope(_prefetchScopeId);
    }

    [RelayCommand]
    private async Task RefreshStorageAsync(CancellationToken ct)
    {
        if (_reloadContentsAsync is null || IsRefreshingStorage)
            return;

        IsRefreshingStorage = true;

        try
        {
            await LoadContentsAsync(true, ct);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Storage refresh cancelled";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsRefreshingStorage = false;
        }
    }

    public async Task LoadContentsAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_reloadContentsAsync is null)
            return;

        IsBusy = true;
        ErrorMessage = null;

        try
        {
            var contents = await _reloadContentsAsync(forceRefresh, ct);
            SetContents(contents);

            if (_pricingService is not null)
            {
                await LoadCachedPricesAsync(ct);
                if (!_disposed && _settingsService?.UseBulkPriceFeed == true)
                    _ = LoadBulkPricesAsync(_lifecycleCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = forceRefresh ? "Storage refresh cancelled" : "Storage loading cancelled";
            throw;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            throw;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SetContents(IReadOnlyList<InventoryItem> contents)
    {
        TotalItemCount = contents.Count;

        var iconByDefIndex = InventoryViewModel.BuildIconMap(contents);

        InventoryItemViewModel CreateVm(InventoryItem item)
            => InventoryViewModel.CreateViewModel(item, _itemDefs, iconByDefIndex);

        _allItems = contents
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Id)
            .Select(CreateVm)
            .ToList();

        _allGroups = _allItems
            .GroupBy(vm => vm.Source.GroupKey)
            .Select(g => new InventoryGroupViewModel(g))
            .OrderByDescending(g => g.Count)
            .ToList();

        RebuildPriceIndexes();

        var types = _allItems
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
        foreach (var item in _allItems)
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
        foreach (var group in _allGroups)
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
                foreach (var i in matchedItems)
                {
                    i.PriceUsd = price;
                    i.PriceUpdatedAt = result.UpdatedAt;
                    i.IsPriceUnavailable = false;
                    i.IsPriceLoading = false;
                }
                summaryAffected = true;
            }

            if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
            {
                foreach (var g in matchedGroups)
                    g.UpdatePrice(price, result.UpdatedAt, isUnavailable: false);
                summaryAffected = true;
            }
        }
        else if (result.IsUnavailable)
        {
            if (_itemsByMhn.TryGetValue(marketHashName, out var matchedItems))
            {
                foreach (var i in matchedItems)
                {
                    if (!i.PriceUsd.HasValue)
                        i.IsPriceUnavailable = true;
                    i.IsPriceLoading = false;
                }
            }

            if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
            {
                foreach (var g in matchedGroups)
                {
                    if (!g.UnitPriceUsd.HasValue)
                        g.UpdatePrice(null, result.UpdatedAt, isUnavailable: true);
                    else
                        g.IsPriceLoading = false;
                }
            }
        }
        else
        {
            SetPriceLoadingState(marketHashName, isLoading: false);
        }

        return summaryAffected;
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
        RateLimitBannerMessage = InventoryViewModel.FormatRateLimitMessage(status);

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

                RateLimitBannerMessage = InventoryViewModel.FormatRateLimitMessage(status);
                await Task.Delay(1000, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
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

    private void UpdateSummary()
    {
        int totalItems, pricedItems;
        decimal totalValue;
        int groupedCount;

        if (IsGrouped)
        {
            totalItems = Groups.Sum(g => g.Count);
            pricedItems = Groups.Where(g => g.UnitPriceUsd.HasValue).Sum(g => g.Count);
            totalValue = Groups.Where(g => g.TotalPriceUsd.HasValue).Sum(g => g.TotalPriceUsd!.Value);
            groupedCount = Groups.Count;
        }
        else
        {
            totalItems = Items.Count;
            pricedItems = Items.Count(i => i.PriceUsd.HasValue);
            totalValue = Items.Where(i => i.PriceUsd.HasValue).Sum(i => i.PriceUsd!.Value);
            groupedCount = 0;
        }

        PriceSummary.Update(totalItems, pricedItems, totalValue, "USD", groupedCount: groupedCount);

        var unfilteredTotalValue = _allItems.Where(i => i.PriceUsd.HasValue).Sum(i => i.PriceUsd!.Value);
        OnTotalPriceChanged?.Invoke(unfilteredTotalValue);
    }

    [RelayCommand]
    private void GoBack()
    {
        _navigation.GoBack();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelViewportPricing();
        if (_pricingService is not null)
        {
            _pricingService.OnPriceFetched -= OnSinglePriceFetched;
            _pricingService.OnRateLimitStateChanged -= OnRateLimitStateChanged;
        }
        OnTotalPriceChanged = null;

        try { _lifecycleCts.Cancel(); } catch { }
        _lifecycleCts.Dispose();
        CancelAndDisposeCts(ref _pricingCts);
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
}
