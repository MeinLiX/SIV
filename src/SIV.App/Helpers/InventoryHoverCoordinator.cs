using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SIV.App.Pages;
using SIV.UI.Services;
using SIV.UI.ViewModels;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace SIV.App.Helpers;

internal sealed class InventoryHoverCoordinator : IDisposable
{
    private const double PopupMarginDip = 12;
    private const double PopupGapDip = 10;
    private const double AnchorGapDip = 6;

    private readonly FrameworkElement _rootLayout;
    private readonly Func<InventoryViewModel?> _getViewModel;
    private readonly DispatcherQueueTimer _hoverCloseTimer;
    private readonly HashSet<InventoryHoverWindow> _hoveredWindows = [];

    private FrameworkElement? _hoverAnchor;
    private bool _isPointerOverAnchor;
    private InventoryHoverWindow? _previewWindow;
    private InventoryHoverWindow? _appliedWindow;
    private InventoryHoverWindow? _originsWindow;
    private InventoryHoverWindow? _containerDropsWindow;
    private CancellationTokenSource? _iconResolutionCts;
    private bool _mainWindowHooked;
    private bool _disposed;

    public InventoryHoverCoordinator(
        DispatcherQueue dispatcherQueue,
        FrameworkElement rootLayout,
        Func<InventoryViewModel?> getViewModel)
    {
        _rootLayout = rootLayout;
        _getViewModel = getViewModel;

        _hoverCloseTimer = dispatcherQueue.CreateTimer();
        _hoverCloseTimer.Interval = TimeSpan.FromMilliseconds(120);
        _hoverCloseTimer.IsRepeating = false;
        _hoverCloseTimer.Tick += HoverCloseTimer_Tick;

        AttachMainWindowActivationHook();
    }

    public void AttachMainWindowActivationHook()
    {
        if (_disposed || _mainWindowHooked || App.MainWindow is null)
            return;

        App.MainWindow.Activated += MainWindow_Activated;
        _mainWindowHooked = true;
    }

    public void OnAnchorPointerEntered(FrameworkElement element, InventoryItemViewModel item)
    {
        if (_disposed)
            return;

        AttachMainWindowActivationHook();
        _hoverCloseTimer.Stop();
        _hoverAnchor = element;
        _isPointerOverAnchor = true;
        ShowHoverWindows(item, element);
    }

    public void OnAnchorPointerMoved(FrameworkElement element, InventoryItemViewModel item)
    {
        if (_disposed)
            return;

        if (!ReferenceEquals(element, _hoverAnchor))
        {
            _hoverAnchor = element;
            _isPointerOverAnchor = true;
            ShowHoverWindows(item, element);
        }
    }

    public void OnAnchorPointerExited(FrameworkElement element)
    {
        if (!ReferenceEquals(element, _hoverAnchor))
            return;

        _isPointerOverAnchor = false;
        QueueHoverPopupClose();
    }

    public void CloseHoverWindows()
    {
        _hoverCloseTimer.Stop();
        CtsHelper.CancelAndDispose(ref _iconResolutionCts);
        _getViewModel()?.CancelHoverPrice();

        _previewWindow?.HideWindow();
        _appliedWindow?.HideWindow();
        _originsWindow?.HideWindow();
        _containerDropsWindow?.HideWindow();

        _hoverAnchor = null;
        _isPointerOverAnchor = false;
        _hoveredWindows.Clear();
    }

    public void DisposeHoverWindows()
    {
        CloseHoverWindows();
        DetachMainWindowActivationHook();

        DisposeWindow(ref _previewWindow);
        DisposeWindow(ref _appliedWindow);
        DisposeWindow(ref _originsWindow);
        DisposeWindow(ref _containerDropsWindow);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _hoverCloseTimer.Stop();
        _hoverCloseTimer.Tick -= HoverCloseTimer_Tick;
        DisposeHoverWindows();
    }

    private void DetachMainWindowActivationHook()
    {
        if (!_mainWindowHooked || App.MainWindow is null)
            return;

        App.MainWindow.Activated -= MainWindow_Activated;
        _mainWindowHooked = false;
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
            return;

        _isPointerOverAnchor = false;
        if (_hoveredWindows.Count == 0)
            CloseHoverWindows();
        else
            QueueHoverPopupClose();
    }

    private void HoverWindow_HoverStateChanged(object? sender, bool isInside)
    {
        if (sender is not InventoryHoverWindow window)
            return;

        if (isInside)
        {
            _hoveredWindows.Add(window);
            _hoverCloseTimer.Stop();
        }
        else
        {
            _hoveredWindows.Remove(window);
            QueueHoverPopupClose();
        }
    }

    private void HoverCloseTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        _hoverCloseTimer.Stop();
        if (_isPointerOverAnchor || _hoveredWindows.Count > 0)
            return;

        CloseHoverWindows();
    }

    private void QueueHoverPopupClose()
    {
        if (_isPointerOverAnchor || _hoveredWindows.Count > 0)
            return;

        _hoverCloseTimer.Stop();
        _hoverCloseTimer.Start();
    }

    private InventoryHoverWindow EnsureWindow(ref InventoryHoverWindow? slot, InventoryHoverWindowMode mode)
    {
        if (slot is not null)
            return slot;

        var window = new InventoryHoverWindow(mode);
        window.HoverStateChanged += HoverWindow_HoverStateChanged;
        slot = window;
        return window;
    }

    private void ShowHoverWindows(InventoryItemViewModel item, FrameworkElement anchor)
    {
        CtsHelper.CancelAndDispose(ref _iconResolutionCts);

        var preview = EnsureWindow(ref _previewWindow, InventoryHoverWindowMode.Preview);
        preview.SetItem(item);

        if (item.HasStickerCards)
            EnsureWindow(ref _appliedWindow, InventoryHoverWindowMode.Applied).SetItem(item);
        if (item.HasOrigins)
            EnsureWindow(ref _originsWindow, InventoryHoverWindowMode.Origins).SetItem(item);
        if (item.HasContainerDrops)
            EnsureWindow(ref _containerDropsWindow, InventoryHoverWindowMode.ContainerDrops).SetItem(item);

        UpdateHoverWindows(anchor);

        var vm = _getViewModel();
        vm?.RequestHoverPrice(item);

        var hasUnresolvedDrops = item.ContainerDrops.Any(d => string.IsNullOrEmpty(d.IconUrl));
        var hasUnresolvedOrigins = item.Origins.Any(o => string.IsNullOrEmpty(o.IconUrl));

        if (vm is not null && (hasUnresolvedDrops || hasUnresolvedOrigins))
        {
            var cts = CtsHelper.Replace(ref _iconResolutionCts);
            _ = ResolveAndRefreshIconsAsync(vm, item, anchor, cts);
        }
    }

    private async Task ResolveAndRefreshIconsAsync(
        InventoryViewModel vm,
        InventoryItemViewModel item,
        FrameworkElement anchor,
        CancellationTokenSource cts)
    {
        try
        {
            await vm.ResolveHoverIconsAsync(item, cts.Token);
            if (_disposed || cts.IsCancellationRequested || !ReferenceEquals(_hoverAnchor, anchor))
                return;

            if (item.HasContainerDrops)
                _containerDropsWindow?.SetItem(item, forceRefresh: true);
            if (item.HasOrigins)
                _originsWindow?.SetItem(item, forceRefresh: true);

            UpdateHoverWindows(anchor);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            CtsHelper.TryDisposeIfCurrent(ref _iconResolutionCts, cts);
        }
    }

    private void UpdateHoverWindows(FrameworkElement anchor)
    {
        if (_previewWindow is null || _rootLayout.XamlRoot is null || App.MainWindow is null)
            return;

        if (anchor.DataContext is not InventoryItemViewModel item)
            return;

        var transform = anchor.TransformToVisual(_rootLayout);
        var topLeft = transform.TransformPoint(new Point(0, 0));
        var scale = _rootLayout.XamlRoot.RasterizationScale;
        if (scale <= 0)
            scale = 1.0;

        var mainHwnd = WindowNative.GetWindowHandle(App.MainWindow);
        var clientOrigin = NativeWindowMethods.GetClientOrigin(mainHwnd);
        var anchorScreenX = clientOrigin.X + (int)Math.Round(topLeft.X * scale);
        var anchorScreenY = clientOrigin.Y + (int)Math.Round(topLeft.Y * scale);
        var anchorWidth = (int)Math.Round(anchor.ActualWidth * scale);

        var popupMarginPx = (int)Math.Round(PopupMarginDip * scale);
        var popupGapPx = (int)Math.Round(PopupGapDip * scale);
        var anchorGapPx = (int)Math.Round(AnchorGapDip * scale);

        var mainAppWindow = App.MainWindow.AppWindow;
        var workArea = DisplayArea.GetFromWindowId(mainAppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;

        // Convert physical work-area height to logical DIPs for XAML layout measurement.
        var availableHeightDip = Math.Max(120, (workArea.Height - (popupMarginPx * 2)) / scale);
        _previewWindow.SetAvailableHeight(availableHeightDip);
        _appliedWindow?.SetAvailableHeight(availableHeightDip);
        _originsWindow?.SetAvailableHeight(availableHeightDip);
        _containerDropsWindow?.SetAvailableHeight(availableHeightDip);

        var previewSize = _previewWindow.MeasureWindowSize(scale);
        var appliedSize = item.HasStickerCards && _appliedWindow is not null
            ? _appliedWindow.MeasureWindowSize(scale)
            : new SizeInt32(0, 0);
        var originsSize = item.HasOrigins && _originsWindow is not null
            ? _originsWindow.MeasureWindowSize(scale)
            : new SizeInt32(0, 0);
        var containerDropsSize = item.HasContainerDrops && _containerDropsWindow is not null
            ? _containerDropsWindow.MeasureWindowSize(scale)
            : new SizeInt32(0, 0);

        var rightColumnWidth = Math.Max(Math.Max(appliedSize.Width, originsSize.Width), containerDropsSize.Width);
        var hasRightColumn = item.HasStickerCards || item.HasOrigins || item.HasContainerDrops;
        var groupWidth = previewSize.Width + (hasRightColumn ? popupGapPx + rightColumnWidth : 0);

        var stackHeight = 0;
        if (item.HasStickerCards)
            stackHeight += appliedSize.Height;
        if (item.HasStickerCards && item.HasOrigins)
            stackHeight += popupGapPx;
        if (item.HasOrigins)
            stackHeight += originsSize.Height;
        if ((item.HasStickerCards || item.HasOrigins) && item.HasContainerDrops)
            stackHeight += popupGapPx;
        if (item.HasContainerDrops)
            stackHeight += containerDropsSize.Height;

        var groupHeight = Math.Max(previewSize.Height, stackHeight);

        var preferredPreviewX = anchorScreenX + anchorWidth + anchorGapPx;
        var fallbackPreviewX = anchorScreenX - groupWidth - anchorGapPx;
        var previewX = preferredPreviewX + groupWidth <= workArea.X + workArea.Width - popupMarginPx
            ? preferredPreviewX
            : fallbackPreviewX;

        var minPreviewX = workArea.X + popupMarginPx;
        var maxPreviewX = Math.Max(minPreviewX, workArea.X + workArea.Width - groupWidth - popupMarginPx);
        previewX = Math.Clamp(previewX, minPreviewX, maxPreviewX);

        var preferredPreviewY = anchorScreenY;
        var minPreviewY = workArea.Y + popupMarginPx;
        var maxPreviewY = Math.Max(minPreviewY, workArea.Y + workArea.Height - groupHeight - popupMarginPx);
        var previewY = Math.Clamp(preferredPreviewY, minPreviewY, maxPreviewY);

        _previewWindow.ShowAt(previewX, previewY, previewSize);

        var sideX = previewX + previewSize.Width + popupGapPx;
        var sideY = previewY;

        if (item.HasStickerCards && _appliedWindow is not null)
        {
            _appliedWindow.ShowAt(sideX, sideY, appliedSize);
            sideY += appliedSize.Height + popupGapPx;
        }
        else
        {
            _appliedWindow?.HideWindow();
        }

        if (item.HasOrigins && _originsWindow is not null)
        {
            _originsWindow.ShowAt(sideX, sideY, originsSize);
            sideY += originsSize.Height + popupGapPx;
        }
        else
        {
            _originsWindow?.HideWindow();
        }

        if (item.HasContainerDrops && _containerDropsWindow is not null)
        {
            _containerDropsWindow.ShowAt(sideX, sideY, containerDropsSize);
        }
        else
        {
            _containerDropsWindow?.HideWindow();
        }
    }

    private void DisposeWindow(ref InventoryHoverWindow? window)
    {
        if (window is null)
            return;

        var current = window;
        window = null;
        current.HoverStateChanged -= HoverWindow_HoverStateChanged;
        try
        {
            current.Close();
        }
        catch
        {
        }
    }
}
