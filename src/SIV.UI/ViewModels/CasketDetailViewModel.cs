using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private List<InventoryItemViewModel> _allItems = [];
    private List<InventoryGroupViewModel> _allGroups = [];
    private Dictionary<string, List<InventoryItemViewModel>> _itemsByMhn = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<InventoryGroupViewModel>> _groupsByMhn = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _pricingCts;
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

    public string PricingStatusText =>
        PricingTotal > 0 ? $"{PricingProgress} / {PricingTotal}" : string.Empty;

    public string PricingTooltipText =>
        PricingTotal > 0
            ? $"Fetching prices\n\u2713 {PricingProgress} fetched  \u2717 {PricingFailed} failed  \u23f3 {Math.Max(0, PricingTotal - PricingProgress - PricingFailed)} remaining"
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
        uint appId = 0)
    {
        _navigation = navigation;
        _pricingService = pricingService;
        _itemDefs = itemDefs;
        _settingsService = settingsService;
        _reloadContentsAsync = reloadContentsAsync;
        _appId = appId;
        CasketName = casketName;
        CasketDescription = casketDescription ?? string.Empty;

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
            await LoadCachedPricesAsync();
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

    private async Task LoadCachedPricesAsync()
    {
        var names = _allItems
            .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
            .Select(i => i.MarketHashName)
            .Distinct()
            .ToList();

        if (names.Count == 0) return;

        var cached = await _pricingService!.LoadCachedPricesAsync(names);
        if (_disposed || cached.Count == 0) return;

        var applied = false;
        foreach (var result in cached)
        {
            if (result.PriceUSD is { } price)
            {
                PropagatePrice(result.MarketHashName, price, result.UpdatedAt);
                applied = true;
            }
        }

        if (applied)
            UpdateSummary();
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
        _pricingCts = new CancellationTokenSource();

        try
        {
            var marketNames = _allItems
                .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
                .Select(i => i.MarketHashName)
                .Distinct()
                .ToList();

            PricingTotal = marketNames.Count;
            PricingProgress = 0;
            PricingFailed = 0;

            var failed = 0;
            foreach (var name in marketNames)
            {
                _pricingCts.Token.ThrowIfCancellationRequested();
                var result = await _pricingService.FetchSinglePriceAsync(name, false, _pricingCts.Token);
                PricingProgress++;

                if (result?.PriceUSD is { } price)
                    ApplyPriceToAll(name, price, result.UpdatedAt);
                else
                {
                    failed++;
                    PricingFailed = failed;
                }

                OnPropertyChanged(nameof(PricingStatusText));
                OnPropertyChanged(nameof(PricingTooltipText));
            }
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
            _pricingCts?.Dispose();
            _pricingCts = null;
        }
    }

    [RelayCommand]
    private void CancelFetchPrices()
    {
        _pricingCts?.Cancel();
    }

    [RelayCommand]
    private async Task RefreshGroupPriceAsync(InventoryGroupViewModel group, CancellationToken ct)
    {
        if (_pricingService is null || string.IsNullOrEmpty(group.MarketHashName) || !group.CanFetchPrice)
            return;

        group.IsRefreshingPrice = true;
        try
        {
            var result = await _pricingService.FetchSinglePriceAsync(group.MarketHashName, forceRefresh: true, ct);
            if (result?.PriceUSD is { } price)
                ApplyPriceToAll(group.MarketHashName, price, result.UpdatedAt);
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
            var result = await _pricingService.FetchSinglePriceAsync(item.MarketHashName, forceRefresh: true, ct);
            if (result?.PriceUSD is { } price)
                ApplyPriceToAll(item.MarketHashName, price, result.UpdatedAt);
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
                await LoadCachedPricesAsync();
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

    private void ApplyPriceToAll(string marketHashName, decimal price, DateTime? updatedAt = null, bool immediateSummary = true)
    {
        PropagatePrice(marketHashName, price, updatedAt);
        if (immediateSummary)
            UpdateSummary();
        else
            ScheduleSummaryUpdate();
    }

    private void PropagatePrice(string marketHashName, decimal price, DateTime? updatedAt = null)
    {
        if (string.IsNullOrEmpty(marketHashName))
            return;

        if (_itemsByMhn.TryGetValue(marketHashName, out var matchedItems))
        {
            foreach (var i in matchedItems)
            {
                i.PriceUsd = price;
                i.PriceUpdatedAt = updatedAt;
            }
        }

        if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
        {
            foreach (var g in matchedGroups)
                g.UpdatePrice(price);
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

        OnTotalPriceChanged = null;

        CancelAndDisposeCts(ref _pricingCts);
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
