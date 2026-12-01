using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SIV.UI.ViewModels;

namespace SIV.App.Pages;

public sealed partial class CasketContentPage : Page
{
    private const int PrefetchBufferSize = 8;
    private readonly DispatcherQueueTimer _viewportPriceTimer;
    private readonly Dictionary<InventoryItemViewModel, int> _realizedItems = [];
    private readonly Dictionary<InventoryGroupViewModel, int> _realizedGroups = [];

    public CasketDetailViewModel ViewModel { get; private set; } = null!;

    public CasketContentPage()
    {
        this.InitializeComponent();
        _viewportPriceTimer = DispatcherQueue.CreateTimer();
        _viewportPriceTimer.Interval = TimeSpan.FromMilliseconds(150);
        _viewportPriceTimer.IsRepeating = false;
        _viewportPriceTimer.Tick += ViewportPriceTimer_Tick;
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
            ScheduleViewportPriceUpdate();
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
        _viewportPriceTimer.Stop();
        _realizedItems.Clear();
        _realizedGroups.Clear();
        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ViewModel.CancelViewportPricing();
        }
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CasketDetailViewModel.Items))
        {
            _realizedItems.Clear();
            ScheduleViewportPriceUpdate();
        }
        else if (e.PropertyName is nameof(CasketDetailViewModel.Groups))
        {
            _realizedGroups.Clear();
            ScheduleViewportPriceUpdate();
        }
        else if (e.PropertyName is nameof(CasketDetailViewModel.IsGrouped)
                 or nameof(CasketDetailViewModel.TotalItemCount))
        {
            ScheduleViewportPriceUpdate();
        }
    }

    private void CasketList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Phase != 0)
            return;

        if (args.Item is InventoryItemViewModel item)
        {
            if (args.InRecycleQueue)
                _realizedItems.Remove(item);
            else
                _realizedItems[item] = args.ItemIndex;
        }
        else if (args.Item is InventoryGroupViewModel group)
        {
            if (args.InRecycleQueue)
                _realizedGroups.Remove(group);
            else
                _realizedGroups[group] = args.ItemIndex;
        }

        ScheduleViewportPriceUpdate();
    }

    private void ScheduleViewportPriceUpdate()
    {
        if (ViewModel is null || ViewModel.TotalItemCount == 0)
            return;

        _viewportPriceTimer.Stop();
        _viewportPriceTimer.Start();
    }

    private void ViewportPriceTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (ViewModel is null || ViewModel.TotalItemCount == 0)
            return;

        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefetch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (ViewModel.IsGrouped)
        {
            var groups = ViewModel.Groups;
            var minIdx = int.MaxValue;
            var maxIdx = -1;

            foreach (var (group, idx) in _realizedGroups)
            {
                if (idx < minIdx) minIdx = idx;
                if (idx > maxIdx) maxIdx = idx;
                if (group.CanFetchPrice && !string.IsNullOrEmpty(group.MarketHashName))
                    visible.Add(group.MarketHashName);
            }

            if (groups.Count > 0)
            {
                if (maxIdx < 0)
                {
                    minIdx = 0;
                    maxIdx = Math.Min(groups.Count - 1, 14);
                    for (var i = minIdx; i <= maxIdx; i++)
                    {
                        var g = groups[i];
                        if (g.CanFetchPrice && !string.IsNullOrEmpty(g.MarketHashName))
                            visible.Add(g.MarketHashName);
                    }
                }

                var start = Math.Max(0, minIdx - PrefetchBufferSize);
                var end = Math.Min(groups.Count - 1, maxIdx + PrefetchBufferSize);
                for (var i = start; i <= end; i++)
                {
                    var g = groups[i];
                    if (g.CanFetchPrice && !string.IsNullOrEmpty(g.MarketHashName) && !visible.Contains(g.MarketHashName))
                        prefetch.Add(g.MarketHashName);
                }
            }
        }
        else
        {
            var items = ViewModel.Items;
            var minIdx = int.MaxValue;
            var maxIdx = -1;

            foreach (var (item, idx) in _realizedItems)
            {
                if (idx < minIdx) minIdx = idx;
                if (idx > maxIdx) maxIdx = idx;
                if (item.CanFetchPrice && !string.IsNullOrEmpty(item.MarketHashName))
                    visible.Add(item.MarketHashName);
            }

            if (items.Count > 0)
            {
                if (maxIdx < 0)
                {
                    minIdx = 0;
                    maxIdx = Math.Min(items.Count - 1, 14);
                    for (var i = minIdx; i <= maxIdx; i++)
                    {
                        var item = items[i];
                        if (item.CanFetchPrice && !string.IsNullOrEmpty(item.MarketHashName))
                            visible.Add(item.MarketHashName);
                    }
                }

                var start = Math.Max(0, minIdx - PrefetchBufferSize);
                var end = Math.Min(items.Count - 1, maxIdx + PrefetchBufferSize);
                for (var i = start; i <= end; i++)
                {
                    var item = items[i];
                    if (item.CanFetchPrice && !string.IsNullOrEmpty(item.MarketHashName) && !visible.Contains(item.MarketHashName))
                        prefetch.Add(item.MarketHashName);
                }
            }
        }

        ViewModel.UpdateVisibleMarketNames(visible, prefetch);
    }

    private void ErrorBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel?.ClearError();
    }
}
