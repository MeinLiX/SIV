using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Globalization;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SIV.App.Converters;
using SIV.UI.ViewModels;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace SIV.App.Pages;

public sealed partial class InventoryHoverWindow : Window, INotifyPropertyChanged
{
    private const double WindowOuterWidthPadding = 10;
    private const double WindowOuterHeightPadding = 16;
    private const double PreviewChromeHeight = 32;
    private const double CollectionMinWidth = 156;
    private const double CollectionMaxWidth = 760;
    private const double PreviewWidth = 400;
    private const double PreviewMinHeight = 470;
    private const double CollectionMinHeight = 88;
    private const double StickerColumnWidth = 120;
    private const double OriginColumnWidth = 140;
    private const double ContainerDropColumnWidth = 172;
    private const double StickerCardHeight = 156;
    private const double OriginCardHeight = 172;
    private const double ContainerDropCardHeight = 188;
    private const double CollectionChromeWidth = 30;
    private const double CollectionHeaderHeight = 58;
    private static readonly HexStringToBrushConverter BrushConverter = new();
    private static readonly StringToImageSourceConverter ImageConverter = new();

    private readonly nint _hwnd;
    private readonly AppWindow _appWindow;
    private readonly InventoryHoverWindowMode _mode;
    private Action<ElementTheme>? _themeChangedHandler;
    private double _maxAvailableHeightDip = 720;

    public event EventHandler<bool>? HoverStateChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public InventoryItemViewModel? Item { get; private set; }

    public static Visibility ToVis(bool value)
        => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility ToNonEmptyVis(string? value)
        => string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility ToEmptyVis(string? value)
        => string.IsNullOrEmpty(value) ? Visibility.Visible : Visibility.Collapsed;

    public static Brush? ToBrush(string? hex)
        => string.IsNullOrWhiteSpace(hex)
            ? null
            : BrushConverter.Convert(hex, typeof(Brush), null!, string.Empty) as Brush;

    public static ImageSource? ToImage(string? url, int decodeWidth)
        => string.IsNullOrWhiteSpace(url)
            ? null
            : ImageConverter.Convert(url, typeof(ImageSource), decodeWidth, string.Empty) as ImageSource;

    public InventoryHoverWindow(InventoryHoverWindowMode mode)
    {
        InitializeComponent();

        _mode = mode;
        _hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow;

        ConfigureWindowChrome();
        ConfigureMode();

        RootHitTarget.RequestedTheme = App.CurrentTheme;
        _themeChangedHandler = theme => RootHitTarget.RequestedTheme = theme;
        App.ThemeChanged += _themeChangedHandler;
        Closed += InventoryHoverWindow_Closed;

        RootHitTarget.PointerEntered += (_, _) => HoverStateChanged?.Invoke(this, true);
        RootHitTarget.PointerExited += (_, _) => HoverStateChanged?.Invoke(this, false);

        // Initialize desktop XAML content without activating or stealing focus from MainWindow.
        NativeWindowMethods.ShowWindow(_hwnd, NativeWindowMethods.SW_SHOWNOACTIVATE);
        _appWindow.Hide();
    }

    private void InventoryHoverWindow_Closed(object sender, WindowEventArgs args)
    {
        Closed -= InventoryHoverWindow_Closed;
        if (_themeChangedHandler is not null)
        {
            App.ThemeChanged -= _themeChangedHandler;
            _themeChangedHandler = null;
        }
    }

    public void SetItem(InventoryItemViewModel item, bool forceRefresh = false)
    {
        if (ReferenceEquals(Item, item))
        {
            UpdateCollectionContent(forceReset: forceRefresh);
            return;
        }

        Item = item;
        OnPropertyChanged(nameof(Item));
        Bindings.Update();
        UpdateCollectionContent(forceReset: false);
    }

    public void ShowAt(int x, int y)
    {
        var scale = NativeWindowMethods.GetScaleFactor(_hwnd);
        ShowAt(x, y, MeasureWindowSize(scale));
    }

    public void ShowAt(int x, int y, SizeInt32 size)
    {
        _appWindow.MoveAndResize(new RectInt32(x, y, size.Width, size.Height));
        _appWindow.Show(false);
    }

    public void HideWindow()
    {
        _appWindow.Hide();
    }

    public void SetAvailableHeight(double availableHeightDip)
    {
        _maxAvailableHeightDip = Math.Max(
            _mode == InventoryHoverWindowMode.Preview ? PreviewMinHeight : CollectionMinHeight,
            availableHeightDip);
    }

    public SizeInt32 MeasureWindowSize(double rasterizationScale = 0)
    {
        var scale = rasterizationScale > 0 ? rasterizationScale : NativeWindowMethods.GetScaleFactor(_hwnd);
        if (scale <= 0)
            scale = 1.0;

        FrameworkElement visibleRoot = _mode == InventoryHoverWindowMode.Preview ? PreviewRoot : CollectionRoot;
        var widthConstraint = _mode == InventoryHoverWindowMode.Preview
            ? PreviewWidth
            : CollectionRoot.Width > 0
                ? CollectionRoot.Width
                : CollectionMinWidth;

        if (_mode == InventoryHoverWindowMode.Preview)
        {
            var previewViewportWidth = Math.Max(0, PreviewWidth - PreviewChromeHeight);
            PreviewContent.Measure(new Size(previewViewportWidth, double.PositiveInfinity));
            PreviewContent.UpdateLayout();

            var desiredContentHeight = Math.Ceiling(PreviewContent.DesiredSize.Height);
            var maxWindowHeight = Math.Max(PreviewMinHeight, _maxAvailableHeightDip);
            var maxViewportHeight = Math.Max(0, maxWindowHeight - PreviewChromeHeight);
            var viewportHeight = Math.Min(desiredContentHeight, maxViewportHeight);
            var desiredWindowHeight = Math.Clamp(viewportHeight + PreviewChromeHeight, PreviewMinHeight, maxWindowHeight);

            PreviewScrollViewer.MaxHeight = maxViewportHeight;
            PreviewScrollViewer.Height = viewportHeight;
            PreviewRoot.Height = desiredWindowHeight;
            PreviewRoot.MaxHeight = maxWindowHeight;
        }

        visibleRoot.Measure(new Size(widthConstraint, double.PositiveInfinity));
        visibleRoot.UpdateLayout();

        var measuredWidth = visibleRoot.ActualWidth > 0 ? visibleRoot.ActualWidth : visibleRoot.DesiredSize.Width;
        var measuredHeight = visibleRoot.ActualHeight > 0 ? visibleRoot.ActualHeight : visibleRoot.DesiredSize.Height;
        var widthDip = Math.Max(
            _mode == InventoryHoverWindowMode.Preview ? PreviewWidth : Math.Ceiling(widthConstraint),
            Math.Ceiling(measuredWidth));
        var heightDip = Math.Max(
            _mode == InventoryHoverWindowMode.Preview ? PreviewMinHeight : Math.Ceiling(CollectionRoot.Height),
            Math.Ceiling(measuredHeight));

        return new SizeInt32(
            (int)Math.Ceiling((widthDip + WindowOuterWidthPadding) * scale),
            (int)Math.Ceiling((heightDip + WindowOuterHeightPadding) * scale));
    }

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SystemBackdrop = null;

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
        }

        _appWindow.IsShownInSwitchers = false;
    }

    private void ConfigureMode()
    {
        var isPreview = _mode == InventoryHoverWindowMode.Preview;
        PreviewRoot.Visibility = isPreview ? Visibility.Visible : Visibility.Collapsed;
        CollectionRoot.Visibility = isPreview ? Visibility.Collapsed : Visibility.Visible;

        if (!isPreview)
        {
            CollectionTitleText.Text = _mode switch
            {
                InventoryHoverWindowMode.Applied => "Applied",
                InventoryHoverWindowMode.Origins => "Drops from",
                InventoryHoverWindowMode.ContainerDrops => "Possible drops",
                _ => string.Empty
            };
            CollectionScrollViewer.MaxHeight = _mode == InventoryHoverWindowMode.Applied ? 300 : 360;
        }
    }

    private void UpdateCollectionContent(bool forceReset)
    {
        if (Item is null || _mode == InventoryHoverWindowMode.Preview)
            return;

        if (forceReset)
            CollectionItemsControl.ItemsSource = null;

        var maxViewportHeight = Math.Max(
            80,
            Math.Min(_maxAvailableHeightDip - CollectionHeaderHeight, _mode == InventoryHoverWindowMode.Applied ? 300 : 360));

        if (_mode == InventoryHoverWindowMode.Applied)
        {
            CollectionCountText.Text = Item.StickerCards.Count.ToString(CultureInfo.InvariantCulture);
            CollectionItemsControl.ItemTemplate = (DataTemplate)RootHitTarget.Resources["InventoryStickerCardTemplate"];
            CollectionItemsControl.ItemsSource = Item.StickerCards;
            UpdateCollectionLayout(Item.StickerCards.Count, StickerColumnWidth, StickerCardHeight, maxViewportHeight, 4);
        }
        else if (_mode == InventoryHoverWindowMode.Origins)
        {
            CollectionCountText.Text = Item.Origins.Count.ToString(CultureInfo.InvariantCulture);
            CollectionItemsControl.ItemTemplate = (DataTemplate)RootHitTarget.Resources["InventoryOriginCardTemplate"];
            CollectionItemsControl.ItemsSource = Item.Origins;
            UpdateCollectionLayout(Item.Origins.Count, OriginColumnWidth, OriginCardHeight, maxViewportHeight, 5);
        }
        else
        {
            CollectionCountText.Text = Item.ContainerDrops.Count.ToString(CultureInfo.InvariantCulture);
            CollectionItemsControl.ItemTemplate = (DataTemplate)RootHitTarget.Resources["InventoryContainerDropTemplate"];
            CollectionItemsControl.ItemsSource = Item.ContainerDrops;
            UpdateCollectionLayout(Item.ContainerDrops.Count, ContainerDropColumnWidth, ContainerDropCardHeight, maxViewportHeight, 4);
        }
    }

    private void UpdateCollectionLayout(
        int itemCount,
        double columnWidth,
        double fallbackItemHeight,
        double maxViewportHeight,
        int maxColumns)
    {
        if (itemCount <= 0)
        {
            CollectionItemsControl.Width = double.NaN;
            CollectionRoot.Width = CollectionMinWidth;
            CollectionScrollViewer.Height = 0;
            CollectionRoot.Height = CollectionMinHeight;
            return;
        }

        var bestColumns = 1;
        var bestItemsWidth = columnWidth;
        var bestContentHeight = fallbackItemHeight;
        var bestVisibleRatio = -1d;
        var bestRootWidth = CollectionMinWidth;

        // Compute optimal column count analytically in O(1) instead of running
        // up to 5 full Measure() + UpdateLayout() passes on non-virtualized WrapGrid items.
        var maxPossibleCols = Math.Min(itemCount, maxColumns);
        for (var columns = 1; columns <= maxPossibleCols; columns++)
        {
            var itemsWidth = columns * columnWidth;
            var rows = (int)Math.Ceiling((double)itemCount / columns);
            var estimatedHeight = Math.Max(fallbackItemHeight, rows * fallbackItemHeight);
            var visibleRatio = Math.Min(1d, maxViewportHeight / estimatedHeight);
            var rootWidth = Math.Clamp(Math.Ceiling(itemsWidth + CollectionChromeWidth), CollectionMinWidth, CollectionMaxWidth);

            var isBetter = visibleRatio > bestVisibleRatio
                || (Math.Abs(visibleRatio - bestVisibleRatio) < 0.001 && rootWidth < bestRootWidth)
                || (Math.Abs(visibleRatio - bestVisibleRatio) < 0.001
                    && Math.Abs(rootWidth - bestRootWidth) < 0.001
                    && columns < bestColumns);

            if (!isBetter)
                continue;

            bestColumns = columns;
            bestItemsWidth = itemsWidth;
            bestContentHeight = estimatedHeight;
            bestVisibleRatio = visibleRatio;
            bestRootWidth = rootWidth;
        }

        CollectionItemsControl.Width = bestItemsWidth;
        CollectionRoot.Width = bestRootWidth;
        CollectionScrollViewer.Height = Math.Min(maxViewportHeight, bestContentHeight);
        CollectionRoot.Height = Math.Max(CollectionMinHeight, CollectionHeaderHeight + CollectionScrollViewer.Height);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
