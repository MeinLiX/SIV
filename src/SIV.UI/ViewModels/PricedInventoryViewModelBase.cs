using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.UI.Services;
using SIV.UI.Utilities;
using System.Collections.ObjectModel;

namespace SIV.UI.ViewModels;

public abstract partial class PricedInventoryViewModelBase : ViewModelBase, IDisposable
{
    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly RateLimitMonitor? _rateLimitMonitor;
    private CancellationTokenSource? _pricingCts;
    private CancellationTokenSource? _bulkLoadCts;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _summaryThrottleCts;
    private bool _itemsFilterDirty = true;
    private bool _groupsFilterDirty = true;
    private bool _suppressFilterOnChange;
    private bool _disposed;

    protected IPricingService? PricingService { get; }
    protected ISettingsService? SettingsService { get; }
    protected UiThreadDispatcher Dispatcher { get; } = new();
    protected PriceIndexStore PriceIndex { get; } = new();
    protected ViewportPricingCoordinator ViewportCoordinator { get; }
    protected CancellationToken LifecycleToken => _lifecycleCts.Token;
    protected bool IsDisposed => _disposed;

    [ObservableProperty]
    private bool _isGrouped;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private SortState _sort = new();

    [ObservableProperty]
    private string _selectedTypeFilter = "All";

    [ObservableProperty]
    private ObservableCollection<string> _availableTypes = ["All"];

    [ObservableProperty]
    private PriceSummaryViewModel _priceSummary = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FetchPricesCommand))]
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

    public int PricingProgressMax => Math.Max(1, PricingTotal);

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

    public string MarketLinkTooltip =>
        SteamMarketUrl.GetTooltip(SettingsService?.OpenLinkIn ?? OpenLinkIn.Browser);

    protected abstract uint MarketAppId { get; }
    protected abstract int EffectiveAppId { get; }
    protected abstract IReadOnlyList<InventoryItemViewModel> AllSourceItems { get; }
    protected abstract IReadOnlyList<InventoryGroupViewModel> AllSourceGroups { get; }

    protected PricedInventoryViewModelBase(
        IPricingService? pricingService,
        ISettingsService? settingsService,
        string scopePrefix,
        bool initialIsGrouped)
    {
        PricingService = pricingService;
        SettingsService = settingsService;
        _isGrouped = initialIsGrouped;

        ViewportCoordinator = new ViewportPricingCoordinator(
            pricingService,
            PriceIndex,
            $"{scopePrefix}:visible",
            $"{scopePrefix}:prefetch",
            () => EffectiveAppId,
            result => ApplyPriceResult(result, immediateSummary: true));

        if (pricingService is not null)
        {
            pricingService.OnPriceFetched += OnSinglePriceFetched;
            _rateLimitMonitor = new RateLimitMonitor(
                pricingService,
                Dispatcher,
                (isLimited, message) =>
                {
                    IsRateLimited = isLimited;
                    RateLimitBannerMessage = message;
                });
        }

        Sort.SortChanged += OnSortChanged;
    }

    partial void OnIsPricingRunningChanged(bool value) => OnPropertyChanged(nameof(IsPricingIndeterminate));
    partial void OnSearchTextChanged(string value) => ScheduleDebouncedFilter();
    partial void OnIsGroupedChanged(bool value) => ApplyFilter(markAllDirty: false);
    partial void OnSelectedTypeFilterChanged(string value)
    {
        if (!_suppressFilterOnChange)
            ApplyFilter(markAllDirty: true);
    }

    private void OnSortChanged() => ApplyFilter(markAllDirty: true);

    private bool CanFetchPrices() => !IsPricingRunning && PricingService is not null;

    [RelayCommand(CanExecute = nameof(CanFetchPrices))]
    private async Task FetchPricesAsync()
    {
        if (PricingService is null || IsPricingRunning || _disposed)
            return;

        var marketNames = PriceIndexStore.GetFetchableMarketNames(AllSourceItems);
        if (marketNames.Count == 0)
            return;

        IsPricingRunning = true;
        ErrorMessage = null;
        ResetPricingProgress(total: 0);

        var cts = CtsHelper.Replace(ref _pricingCts, LifecycleToken);

        try
        {
            await RunPriceFetchCoreAsync(marketNames, cts.Token);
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
            CtsHelper.TryDisposeIfCurrent(ref _pricingCts, cts);
        }
    }

    [RelayCommand]
    private void CancelFetchPrices()
    {
        CtsHelper.CancelSafe(_pricingCts);
    }

    [RelayCommand]
    private async Task RefreshItemPriceAsync(InventoryItemViewModel item, CancellationToken ct)
    {
        if (_disposed || PricingService is null || string.IsNullOrEmpty(item.MarketHashName) || !item.CanFetchPrice)
            return;

        item.IsRefreshingPrice = true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, LifecycleToken);
        try
        {
            var result = await PricingService.RequestPriorityPriceAsync(
                item.MarketHashName, MarketPricePriority.Immediate, EffectiveAppId, forceRefresh: true, linked.Token);
            if (!_disposed && result is not null)
                ApplyPriceResult(result, immediateSummary: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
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
        if (_disposed || PricingService is null || string.IsNullOrEmpty(group.MarketHashName) || !group.CanFetchPrice)
            return;

        group.IsRefreshingPrice = true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, LifecycleToken);
        try
        {
            var result = await PricingService.RequestPriorityPriceAsync(
                group.MarketHashName, MarketPricePriority.Immediate, EffectiveAppId, forceRefresh: true, linked.Token);
            if (!_disposed && result is not null)
                ApplyPriceResult(result, immediateSummary: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
                ErrorMessage = ex.Message;
        }
        finally
        {
            group.IsRefreshingPrice = false;
        }
    }

    [RelayCommand]
    private void OpenMarketListing(string? marketHashName)
    {
        SteamMarketUrl.Open(
            MarketAppId,
            marketHashName ?? string.Empty,
            SettingsService?.OpenLinkIn ?? OpenLinkIn.Browser);
    }

    [RelayCommand]
    private void ToggleSort(string fieldName)
    {
        if (Enum.TryParse<SortField>(fieldName, out var field))
            Sort.Toggle(field);
    }

    [RelayCommand]
    private void ToggleSortDirection() => Sort.ToggleDirection();

    public void RefreshSettingsBindings()
    {
        OnPropertyChanged(nameof(MarketLinkTooltip));
    }

    public void UpdateVisibleMarketNames(
        IReadOnlyCollection<string> visibleNames,
        IReadOnlyCollection<string>? prefetchNames = null)
    {
        if (_disposed)
            return;

        ViewportCoordinator.UpdateVisibleMarketNames(visibleNames, prefetchNames);
    }

    public void CancelViewportPricing()
    {
        ViewportCoordinator.CancelViewportPricing();
    }

    protected abstract Task RunPriceFetchCoreAsync(IReadOnlyList<string> marketNames, CancellationToken ct);
    protected abstract void SetFilteredItems(IReadOnlyList<InventoryItemViewModel> items);
    protected abstract void SetFilteredGroups(IReadOnlyList<InventoryGroupViewModel> groups);
    protected abstract void UpdateSummary();

    protected void ResetPricingProgress(int total)
        => SetPricingProgress(fetched: 0, failed: 0, total: total);

    protected void SetPricingProgress(int fetched, int failed, int total)
    {
        PricingProgress = fetched;
        PricingFailed = failed;
        PricingTotal = total;
        NotifyPricingProgressProperties();
    }

    protected void NotifyPricingProgressProperties()
    {
        OnPropertyChanged(nameof(PricingCompleted));
        OnPropertyChanged(nameof(PricingPercent));
        OnPropertyChanged(nameof(PricingProgressMax));
        OnPropertyChanged(nameof(IsPricingIndeterminate));
        OnPropertyChanged(nameof(PricingStatusText));
        OnPropertyChanged(nameof(PricingCompactStatusText));
        OnPropertyChanged(nameof(PricingTooltipText));
    }

    protected void RebuildAvailableTypes(IEnumerable<InventoryItemViewModel> items)
    {
        var types = items
            .Select(i => i.BaseName)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AvailableTypes = new ObservableCollection<string>(["All", .. types]);
        if (!AvailableTypes.Contains(SelectedTypeFilter))
        {
            _suppressFilterOnChange = true;
            try
            {
                SelectedTypeFilter = "All";
            }
            finally
            {
                _suppressFilterOnChange = false;
            }
        }
    }

    protected virtual bool MatchesItemFilter(InventoryItemViewModel item, string? term, bool hasTypeFilter)
    {
        if (hasTypeFilter && !item.BaseName.Equals(SelectedTypeFilter, StringComparison.OrdinalIgnoreCase))
            return false;

        if (term is not null)
        {
            return item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.CustomName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.MarketHashName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.BaseName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.TechnicalSummary.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.StickersSummary.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.KeychainSummary.Contains(term, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    protected virtual bool MatchesGroupFilter(InventoryGroupViewModel group, string? term, bool hasTypeFilter)
    {
        if (hasTypeFilter && !group.Items.Any(i => i.BaseName.Equals(SelectedTypeFilter, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (term is not null)
        {
            return group.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || group.MarketHashName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || group.Items.Any(i =>
                    i.CustomName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || i.StickersSummary.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || i.KeychainSummary.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        return true;
    }

    protected void ApplyFilter(bool markAllDirty = true, bool rebuildInactive = false)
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
            var filteredGroups = AllSourceGroups.Where(g => MatchesGroupFilter(g, term, hasTypeFilter));
            SetFilteredGroups(SortHelper.SortGroups(filteredGroups, Sort).ToList());
            _groupsFilterDirty = false;
        }

        if ((!IsGrouped && _itemsFilterDirty) || rebuildInactive)
        {
            var filteredItems = AllSourceItems.Where(i => MatchesItemFilter(i, term, hasTypeFilter));
            SetFilteredItems(SortHelper.SortItems(filteredItems, Sort).ToList());
            _itemsFilterDirty = false;
        }

        UpdateSummary();
    }

    protected void ApplyPriceResult(PriceResult result, bool immediateSummary = true)
    {
        if (PriceIndex.PropagatePriceResult(result))
        {
            if (immediateSummary)
                UpdateSummary();
            else
                ScheduleSummaryUpdate();
        }
    }

    protected void ApplyPrices(IEnumerable<PriceResult> prices)
    {
        if (PriceIndex.PropagatePriceResults(prices))
            UpdateSummary();
    }

    protected async Task LoadCachedPricesAsync(CancellationToken ct = default)
    {
        if (PricingService is null || _disposed)
            return;

        var names = PriceIndexStore.GetFetchableMarketNames(AllSourceItems);
        if (names.Count == 0)
            return;

        var cached = await PricingService.GetCachedPricesAsync(names, EffectiveAppId, includeStale: true, ct);
        if (_disposed || ct.IsCancellationRequested || cached.Count == 0)
            return;

        Dispatcher.Post(() =>
        {
            if (!_disposed && !ct.IsCancellationRequested)
                ApplyPrices(cached.Values);
        });
    }

    protected void TriggerBulkPricesLoadIfEnabled()
    {
        if (_disposed || PricingService is null || SettingsService?.UseBulkPriceFeed != true)
            return;

        var cts = CtsHelper.Replace(ref _bulkLoadCts, LifecycleToken);
        _ = LoadBulkPricesAsync(cts);
    }

    protected void CancelBulkPricesLoad()
    {
        CtsHelper.CancelAndDispose(ref _bulkLoadCts);
    }

    private async Task LoadBulkPricesAsync(CancellationTokenSource cts)
    {
        try
        {
            if (PricingService is null || _disposed)
                return;

            var ct = cts.Token;
            var names = PriceIndexStore.GetFetchableMarketNames(AllSourceItems);
            if (names.Count == 0)
                return;

            var loaded = await PricingService.EnsureBulkPricesLoadedAsync(EffectiveAppId, names, ct);
            if (_disposed || ct.IsCancellationRequested || loaded <= 0)
                return;

            var cached = await PricingService.GetCachedPricesAsync(names, EffectiveAppId, includeStale: true, ct);
            if (_disposed || ct.IsCancellationRequested || cached.Count == 0)
                return;

            Dispatcher.Post(() =>
            {
                if (!_disposed && !ct.IsCancellationRequested)
                    ApplyPrices(cached.Values);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Bulk feed is optional; fail-safe to live lazy pricing
        }
        finally
        {
            CtsHelper.TryDisposeIfCurrent(ref _bulkLoadCts, cts);
        }
    }

    protected void ScheduleDebouncedFilter()
    {
        if (_disposed)
            return;

        _itemsFilterDirty = true;
        _groupsFilterDirty = true;

        if (!Dispatcher.HasContext)
        {
            ApplyFilter(markAllDirty: false);
            return;
        }

        var cts = CtsHelper.Replace(ref _searchDebounceCts, LifecycleToken);
        _ = RunDebouncedFilterAsync(cts);
    }

    private async Task RunDebouncedFilterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(150, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
                return;

            ApplyFilter(markAllDirty: false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            CtsHelper.TryDisposeIfCurrent(ref _searchDebounceCts, cts);
        }
    }

    protected void ScheduleSummaryUpdate()
    {
        if (_disposed)
            return;

        if (!Dispatcher.HasContext)
        {
            UpdateSummary();
            return;
        }

        if (Volatile.Read(ref _summaryThrottleCts) is not null)
            return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(LifecycleToken);
        if (Interlocked.CompareExchange(ref _summaryThrottleCts, cts, null) is not null)
        {
            CtsHelper.DisposeSafe(cts);
            return;
        }

        _ = RunThrottledSummaryAsync(cts);
    }

    private async Task RunThrottledSummaryAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(150, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
                return;

            CtsHelper.TryDisposeIfCurrent(ref _summaryThrottleCts, cts);
            UpdateSummary();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            CtsHelper.TryDisposeIfCurrent(ref _summaryThrottleCts, cts);
        }
    }

    private void OnSinglePriceFetched(PriceResult result)
    {
        if (_disposed)
            return;

        Dispatcher.Post(() =>
        {
            if (!_disposed)
                ApplyPriceResult(result, immediateSummary: false);
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
            return;

        Sort.SortChanged -= OnSortChanged;
        ViewportCoordinator.Dispose();
        _rateLimitMonitor?.Dispose();

        if (PricingService is not null)
            PricingService.OnPriceFetched -= OnSinglePriceFetched;

        CtsHelper.CancelSafe(_lifecycleCts);
        CtsHelper.CancelAndDispose(ref _pricingCts);
        CtsHelper.CancelAndDispose(ref _bulkLoadCts);
        CtsHelper.CancelAndDispose(ref _searchDebounceCts);
        CtsHelper.CancelAndDispose(ref _summaryThrottleCts);
        CtsHelper.DisposeSafe(_lifecycleCts);
    }
}
