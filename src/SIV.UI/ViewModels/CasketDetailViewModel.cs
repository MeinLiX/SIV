using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.UI.Services;
using System.Collections.ObjectModel;

namespace SIV.UI.ViewModels;

public partial class CasketDetailViewModel : PricedInventoryViewModelBase
{
    private readonly INavigationService _navigation;
    private readonly IItemDefinitionProvider? _itemDefs;
    private readonly Func<bool, CancellationToken, Task<IReadOnlyList<InventoryItem>>>? _reloadContentsAsync;
    private readonly uint _appId;

    private List<InventoryItemViewModel> _allItems = [];
    private List<InventoryGroupViewModel> _allGroups = [];

    public ulong CasketId { get; }

    [ObservableProperty]
    private string _casketName = string.Empty;

    [ObservableProperty]
    private string _casketDescription = string.Empty;

    [ObservableProperty]
    private ObservableCollection<InventoryItemViewModel> _items = [];

    [ObservableProperty]
    private ObservableCollection<InventoryGroupViewModel> _groups = [];

    [ObservableProperty]
    private int _totalItemCount;

    [ObservableProperty]
    private bool _isRefreshingStorage;

    public Action<decimal>? OnTotalPriceChanged { get; set; }

    public bool ShowLoadingOverlay => IsBusy;
    public bool HasCasketDescription => !string.IsNullOrWhiteSpace(CasketDescription);

    public override string Title => $"Casket: {CasketName}";

    protected override uint MarketAppId => _appId;
    protected override int EffectiveAppId => _appId > 0 ? (int)_appId : 730;
    protected override IReadOnlyList<InventoryItemViewModel> AllSourceItems => _allItems;
    protected override IReadOnlyList<InventoryGroupViewModel> AllSourceGroups => _allGroups;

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
        : base(
            pricingService,
            settingsService,
            scopePrefix: $"casket:{(casketId > 0 ? casketId.ToString(CultureInfo.InvariantCulture) : Guid.NewGuid().ToString("N")[..8])}",
            initialIsGrouped: true)
    {
        _navigation = navigation;
        _itemDefs = itemDefs;
        _reloadContentsAsync = reloadContentsAsync;
        _appId = appId;
        CasketId = casketId;
        CasketName = casketName;
        CasketDescription = casketDescription ?? string.Empty;

        SetContents(contents ?? []);

        if (PricingService is not null && _allItems.Count > 0)
            _ = LoadCachedPricesSafeAsync();
    }

    partial void OnCasketDescriptionChanged(string value)
        => OnPropertyChanged(nameof(HasCasketDescription));

    protected override void OnIsBusyChangedCore(bool value)
        => OnPropertyChanged(nameof(ShowLoadingOverlay));

    private async Task LoadCachedPricesSafeAsync()
    {
        try
        {
            await LoadCachedPricesAsync(LifecycleToken);
            if (!IsDisposed)
                TriggerBulkPricesLoadIfEnabled();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsDisposed)
                return;

            Dispatcher.Post(() =>
            {
                if (!IsDisposed)
                    ErrorMessage = ex.Message;
            });
        }
    }

    protected override async Task RunPriceFetchCoreAsync(IReadOnlyList<string> marketNames, CancellationToken ct)
    {
        var effectiveAppId = EffectiveAppId;

        if (SettingsService?.UseBulkPriceFeed == true)
        {
            await PricingService!.EnsureBulkPricesLoadedAsync(effectiveAppId, marketNames, ct);
            await LoadCachedPricesAsync(ct);
        }

        var freshMap = await PricingService!.GetCachedPricesAsync(marketNames, effectiveAppId, includeStale: false, ct);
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
            pending = marketNames.ToList();
        }

        SetPricingProgress(fetched, failed, marketNames.Count);

        // Dispatch through the unified deduplicating scheduler at Background priority
        // so visible casket viewport items (Visible) and hover items (Immediate) preempt.
        var tasks = pending.Select(async name =>
        {
            var result = await PricingService.RequestPriorityPriceAsync(
                name, MarketPricePriority.Background, effectiveAppId, forceRefresh: true, ct);

            if (result?.PriceUSD is not null)
                Interlocked.Increment(ref fetched);
            else
                Interlocked.Increment(ref failed);

            Dispatcher.Post(() =>
            {
                if (IsDisposed)
                    return;

                if (result is not null)
                    ApplyPriceResult(result, immediateSummary: false);

                SetPricingProgress(Volatile.Read(ref fetched), Volatile.Read(ref failed), marketNames.Count);
            });
        });

        await Task.WhenAll(tasks);
    }

    [RelayCommand]
    private async Task RefreshStorageAsync(CancellationToken ct)
    {
        if (_reloadContentsAsync is null || IsRefreshingStorage || IsDisposed)
            return;

        IsRefreshingStorage = true;

        try
        {
            await LoadContentsAsync(forceRefresh: true, ct);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed)
                StatusText = "Storage refresh cancelled";
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                ErrorMessage = ex.Message;
        }
        finally
        {
            IsRefreshingStorage = false;
        }
    }

    public async Task LoadContentsAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_reloadContentsAsync is null || IsDisposed)
            return;

        IsBusy = true;
        ErrorMessage = null;
        CancelBulkPricesLoad();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, LifecycleToken);
        var token = linked.Token;

        try
        {
            var contents = await _reloadContentsAsync(forceRefresh, token);
            if (IsDisposed || token.IsCancellationRequested)
                return;

            SetContents(contents);

            if (PricingService is not null)
            {
                await LoadCachedPricesAsync(token);
                if (!IsDisposed && !token.IsCancellationRequested)
                    TriggerBulkPricesLoadIfEnabled();
            }
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed)
                StatusText = forceRefresh ? "Storage refresh cancelled" : "Storage loading cancelled";
            throw;
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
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
        ViewportCoordinator.ClearActiveLoadingIndicators();
        TotalItemCount = contents.Count;

        var iconByDefIndex = InventoryItemViewModelFactory.BuildIconMap(contents);

        _allItems = contents
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.PaintWear)
            .ThenBy(i => i.Id)
            .Select(item => InventoryItemViewModelFactory.CreateViewModel(item, _itemDefs, iconByDefIndex))
            .ToList();

        _allGroups = _allItems
            .GroupBy(vm => vm.Source.GroupKey)
            .Select(g => new InventoryGroupViewModel(g))
            .OrderByDescending(g => g.Count)
            .ToList();

        PriceIndex.Rebuild(_allItems, _allGroups);
        RebuildAvailableTypes(_allItems);
        ApplyFilter(markAllDirty: true);
    }

    protected override void SetFilteredItems(IReadOnlyList<InventoryItemViewModel> items)
        => Items = new ObservableCollection<InventoryItemViewModel>(items);

    protected override void SetFilteredGroups(IReadOnlyList<InventoryGroupViewModel> groups)
        => Groups = new ObservableCollection<InventoryGroupViewModel>(groups);

    protected override void UpdateSummary()
    {
        int totalItems, pricedItems, groupedCount;
        decimal totalValue;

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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            OnTotalPriceChanged = null;

        base.Dispose(disposing);
    }
}
