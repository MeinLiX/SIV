using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SIV.App.Helpers;
using SIV.Application.Interfaces;
using SIV.UI.ViewModels;

namespace SIV.App.Pages;

public sealed partial class InventoryPage : Page, IDisposable
{
    private readonly ViewportPricingTracker _viewportTracker;
    private readonly InventoryHoverCoordinator _hoverCoordinator;

    public InventoryViewModel ViewModel { get; private set; } = null!;

    public InventoryPage()
    {
        this.InitializeComponent();

        _viewportTracker = new ViewportPricingTracker(
            DispatcherQueue,
            ItemsListView,
            GroupsListView,
            getViewModel: () => ViewModel,
            isReady: () => ViewModel is { HasLoadedOnce: true },
            getItems: () => ViewModel.FilteredItems,
            getGroups: () => ViewModel.FilteredGroups);

        _hoverCoordinator = new InventoryHoverCoordinator(
            DispatcherQueue,
            RootLayout,
            getViewModel: () => ViewModel);

        Unloaded += InventoryPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is InventoryViewModel vm)
        {
            if (ViewModel is not null)
                ViewModel.PropertyChanged -= ViewModel_PropertyChanged;

            ViewModel = vm;
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;

            if (App.Services?.GetService<ICasketWindowService>() is { } casketWindows)
                ViewModel.AttachCasketWindowService(casketWindows);
            else
                ViewModel.ShowCasketDialog = OpenCasketWindowFallback;

            ViewModel.RefreshSettingsBindings();
            Bindings.Update();
            _hoverCoordinator.AttachMainWindowActivationHook();
            ViewModel.EnsureInitialLoadStarted();
            _viewportTracker.ScheduleUpdate();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CleanupPage();
    }

    private void InventoryPage_Unloaded(object sender, RoutedEventArgs e)
    {
        CleanupPage();
    }

    public void Dispose()
    {
        _viewportTracker.Cleanup();
        _hoverCoordinator.Dispose();
    }

    private void CleanupPage()
    {
        _viewportTracker.Cleanup();
        _hoverCoordinator.DisposeHoverWindows();

        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ViewModel.ShowCasketDialog = null;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(InventoryViewModel.FilteredItems))
        {
            _viewportTracker.OnItemsReset();
        }
        else if (e.PropertyName is nameof(InventoryViewModel.FilteredGroups))
        {
            _viewportTracker.OnGroupsReset();
        }
        else if (e.PropertyName is nameof(InventoryViewModel.IsGrouped)
                 or nameof(InventoryViewModel.HasLoadedOnce))
        {
            _viewportTracker.ScheduleUpdate();
        }
    }

    private void InventoryList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        _viewportTracker.OnContainerContentChanging(args);
    }

    private static void OpenCasketWindowFallback(CasketDetailViewModel casketVm)
    {
        var window = new CasketDetailWindow(casketVm);
        window.Activate();
    }

    private void OpenGroupedCasket_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button || button.DataContext is not InventoryGroupViewModel group)
            return;

        var caskets = group.Items.Where(i => i.IsCasket).ToList();
        if (caskets.Count == 0)
            return;

        if (caskets.Count == 1)
        {
            ViewModel.OpenCasketItemCommand.Execute(caskets[0]);
            return;
        }

        var flyout = new MenuFlyout();
        foreach (var casket in caskets)
        {
            var label = !string.IsNullOrWhiteSpace(casket.CustomName) ? casket.CustomName : casket.Name;
            var details = new List<string>(2);
            if (!string.IsNullOrEmpty(casket.CasketItemCountDisplay))
                details.Add(casket.CasketItemCountDisplay);
            if (!string.IsNullOrEmpty(casket.CasketTotalPriceDisplay))
                details.Add(casket.CasketTotalPriceDisplay);

            var text = details.Count > 0 ? $"{label} ({string.Join(", ", details)})" : label;
            var item = new MenuFlyoutItem { Text = text };
            var captured = casket;
            item.Click += (_, _) => ViewModel.OpenCasketItemCommand.Execute(captured);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(button);
    }

    private void InventoryItem_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is InventoryItemViewModel item)
            _hoverCoordinator.OnAnchorPointerEntered(element, item);
    }

    private void InventoryItem_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is InventoryItemViewModel item)
            _hoverCoordinator.OnAnchorPointerMoved(element, item);
    }

    private void InventoryItem_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            _hoverCoordinator.OnAnchorPointerExited(element);
    }
}
