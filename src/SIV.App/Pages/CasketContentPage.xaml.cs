using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SIV.App.Helpers;
using SIV.UI.ViewModels;

namespace SIV.App.Pages;

public sealed partial class CasketContentPage : Page
{
    private readonly ViewportPricingTracker _viewportTracker;

    public CasketDetailViewModel ViewModel { get; private set; } = null!;

    public CasketContentPage()
    {
        this.InitializeComponent();

        _viewportTracker = new ViewportPricingTracker(
            DispatcherQueue,
            ItemsListView,
            GroupsListView,
            getViewModel: () => ViewModel,
            isReady: () => ViewModel is { TotalItemCount: > 0 },
            getItems: () => ViewModel.Items,
            getGroups: () => ViewModel.Groups);

        Unloaded += CasketContentPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is CasketDetailViewModel vm)
        {
            if (ViewModel is not null)
                ViewModel.PropertyChanged -= ViewModel_PropertyChanged;

            ViewModel = vm;
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            ViewModel.RefreshSettingsBindings();
            Bindings.Update();
            _viewportTracker.ScheduleUpdate();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CleanupViewportTracking();
    }

    private void CasketContentPage_Unloaded(object sender, RoutedEventArgs e)
    {
        CleanupViewportTracking();
    }

    private void CleanupViewportTracking()
    {
        _viewportTracker.Cleanup();
        if (ViewModel is not null)
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CasketDetailViewModel.Items))
        {
            _viewportTracker.OnItemsReset();
        }
        else if (e.PropertyName is nameof(CasketDetailViewModel.Groups))
        {
            _viewportTracker.OnGroupsReset();
        }
        else if (e.PropertyName is nameof(CasketDetailViewModel.IsGrouped)
                 or nameof(CasketDetailViewModel.TotalItemCount))
        {
            _viewportTracker.ScheduleUpdate();
        }
    }

    private void CasketList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        _viewportTracker.OnContainerContentChanging(args);
    }
}
