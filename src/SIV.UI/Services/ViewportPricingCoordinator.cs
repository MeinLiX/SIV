using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.UI.ViewModels;

namespace SIV.UI.Services;

public sealed class ViewportPricingCoordinator : IDisposable
{
    private static readonly HashSet<string> EmptySet = new(StringComparer.OrdinalIgnoreCase);

    private readonly IPricingService? _pricingService;
    private readonly PriceIndexStore _priceIndex;
    private readonly string _visibleScopeId;
    private readonly string _prefetchScopeId;
    private readonly Func<int> _getAppId;
    private readonly Action<PriceResult>? _onHoverPriceResolved;
    private readonly int _hoverDwellMs;

    private HashSet<string> _activeVisibleMhns = EmptySet;
    private CancellationTokenSource? _hoverPriceCts;
    private bool _disposed;

    public ViewportPricingCoordinator(
        IPricingService? pricingService,
        PriceIndexStore priceIndex,
        string visibleScopeId,
        string prefetchScopeId,
        Func<int> getAppId,
        Action<PriceResult>? onHoverPriceResolved = null,
        int hoverDwellMs = 120)
    {
        _pricingService = pricingService;
        _priceIndex = priceIndex;
        _visibleScopeId = visibleScopeId;
        _prefetchScopeId = prefetchScopeId;
        _getAppId = getAppId;
        _onHoverPriceResolved = onHoverPriceResolved;
        _hoverDwellMs = hoverDwellMs;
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

        var previousVisible = _activeVisibleMhns;
        foreach (var prev in previousVisible)
        {
            if (!visibleSet.Contains(prev))
                _priceIndex.SetLoadingState(prev, isLoading: false);
        }

        _activeVisibleMhns = visibleSet;

        foreach (var name in visibleSet)
            _priceIndex.SetLoadingState(name, isLoading: true, onlyIfUnpriced: true);

        var appId = _getAppId();

        if (visibleSet.Count > 0)
            _pricingService.UpdateScope(_visibleScopeId, visibleSet, MarketPricePriority.Visible, appId);
        else
            _pricingService.CancelScope(_visibleScopeId);

        if (prefetchNames is { Count: > 0 })
        {
            var prefetchList = prefetchNames
                .Where(n => !string.IsNullOrWhiteSpace(n) && !visibleSet.Contains(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (prefetchList.Count > 0)
                _pricingService.UpdateScope(_prefetchScopeId, prefetchList, MarketPricePriority.Prefetch, appId);
            else
                _pricingService.CancelScope(_prefetchScopeId);
        }
        else
        {
            _pricingService.CancelScope(_prefetchScopeId);
        }
    }

    public void ClearActiveLoadingIndicators()
    {
        var previous = _activeVisibleMhns;
        _activeVisibleMhns = EmptySet;

        foreach (var prev in previous)
            _priceIndex.SetLoadingState(prev, isLoading: false);
    }

    public void CancelViewportPricing()
    {
        ClearActiveLoadingIndicators();
        CancelHoverPrice();

        _pricingService?.CancelScope(_visibleScopeId);
        _pricingService?.CancelScope(_prefetchScopeId);
    }

    public void RequestHoverPrice(InventoryItemViewModel item)
    {
        if (_disposed || _pricingService is null || !item.CanFetchPrice || string.IsNullOrEmpty(item.MarketHashName))
            return;

        var cts = CtsHelper.Replace(ref _hoverPriceCts);
        _ = RequestHoverPriceCoreAsync(item.MarketHashName, cts);
    }

    public void CancelHoverPrice()
    {
        CtsHelper.CancelAndDispose(ref _hoverPriceCts);
    }

    private async Task RequestHoverPriceCoreAsync(string marketHashName, CancellationTokenSource cts)
    {
        try
        {
            if (_hoverDwellMs > 0)
                await Task.Delay(_hoverDwellMs, cts.Token);

            if (_disposed || cts.IsCancellationRequested)
                return;

            _priceIndex.SetLoadingState(marketHashName, isLoading: true, onlyIfUnpriced: true);

            var result = await _pricingService!.RequestPriorityPriceAsync(
                marketHashName,
                MarketPricePriority.Immediate,
                _getAppId(),
                forceRefresh: false,
                cts.Token);

            if (_disposed || cts.IsCancellationRequested)
                return;

            if (result is not null)
                _onHoverPriceResolved?.Invoke(result);
            else
                _priceIndex.SetLoadingState(marketHashName, isLoading: false);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && !_activeVisibleMhns.Contains(marketHashName))
                _priceIndex.SetLoadingState(marketHashName, isLoading: false);
        }
        catch
        {
            if (!_disposed)
                _priceIndex.SetLoadingState(marketHashName, isLoading: false);
        }
        finally
        {
            CtsHelper.TryDisposeIfCurrent(ref _hoverPriceCts, cts);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelViewportPricing();
    }
}
