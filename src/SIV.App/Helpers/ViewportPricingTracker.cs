using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SIV.UI.ViewModels;

namespace SIV.App.Helpers;

internal sealed class ViewportPricingTracker
{
    private const int PrefetchBufferSize = 8;
    private const int FallbackVisibleCount = 15;

    private readonly DispatcherQueueTimer _timer;
    private readonly ListViewBase _itemsListView;
    private readonly ListViewBase _groupsListView;
    private readonly Func<PricedInventoryViewModelBase?> _getViewModel;
    private readonly Func<bool> _isReady;
    private readonly Func<IReadOnlyList<InventoryItemViewModel>> _getItems;
    private readonly Func<IReadOnlyList<InventoryGroupViewModel>> _getGroups;

    private readonly Dictionary<InventoryItemViewModel, int> _realizedItems = [];
    private readonly Dictionary<InventoryGroupViewModel, int> _realizedGroups = [];
    private ScrollViewer? _itemsScrollViewer;
    private ScrollViewer? _groupsScrollViewer;

    public ViewportPricingTracker(
        DispatcherQueue dispatcherQueue,
        ListViewBase itemsListView,
        ListViewBase groupsListView,
        Func<PricedInventoryViewModelBase?> getViewModel,
        Func<bool> isReady,
        Func<IReadOnlyList<InventoryItemViewModel>> getItems,
        Func<IReadOnlyList<InventoryGroupViewModel>> getGroups)
    {
        _itemsListView = itemsListView;
        _groupsListView = groupsListView;
        _getViewModel = getViewModel;
        _isReady = isReady;
        _getItems = getItems;
        _getGroups = getGroups;

        _timer = dispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(150);
        _timer.IsRepeating = false;
        _timer.Tick += Timer_Tick;
    }

    public void OnContainerContentChanging(ContainerContentChangingEventArgs args)
    {
        if (args.Phase != 0)
            return;

        EnsureScrollViewersAttached();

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

        ScheduleUpdate();
    }

    public void OnItemsReset()
    {
        _realizedItems.Clear();
        ScheduleUpdate();
    }

    public void OnGroupsReset()
    {
        _realizedGroups.Clear();
        ScheduleUpdate();
    }

    public void ScheduleUpdate()
    {
        var vm = _getViewModel();
        if (vm is null)
        {
            _timer.Stop();
            return;
        }

        if (!_isReady())
        {
            _timer.Stop();
            vm.CancelViewportPricing();
            return;
        }

        EnsureScrollViewersAttached();
        _timer.Stop();
        _timer.Start();
    }

    public void Cleanup()
    {
        _timer.Stop();
        DetachScrollViewers();
        _realizedItems.Clear();
        _realizedGroups.Clear();
        _getViewModel()?.CancelViewportPricing();
    }

    private void Timer_Tick(DispatcherQueueTimer sender, object args)
    {
        var vm = _getViewModel();
        if (vm is null)
            return;

        if (!_isReady())
        {
            vm.CancelViewportPricing();
            return;
        }

        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefetch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (vm.IsGrouped)
        {
            CollectVisibleAndPrefetch(
                _groupsListView,
                _getGroups(),
                _realizedGroups,
                static g => g.CanFetchPrice,
                static g => g.MarketHashName,
                visible,
                prefetch);
        }
        else
        {
            CollectVisibleAndPrefetch(
                _itemsListView,
                _getItems(),
                _realizedItems,
                static i => i.CanFetchPrice,
                static i => i.MarketHashName,
                visible,
                prefetch);
        }

        vm.UpdateVisibleMarketNames(visible, prefetch);
    }

    private static void CollectVisibleAndPrefetch<T>(
        ListViewBase listView,
        IReadOnlyList<T> source,
        Dictionary<T, int> realized,
        Func<T, bool> canFetch,
        Func<T, string> getMhn,
        HashSet<string> visible,
        HashSet<string> prefetch)
        where T : notnull
    {
        if (source.Count == 0)
            return;

        int minIdx;
        int maxIdx;

        // Prefer exact visible viewport bounds from ItemsStackPanel over WinUI's
        // pre-realized CacheLength containers (~4 viewports) so Visible priority stays tight.
        if (listView.ItemsPanelRoot is ItemsStackPanel panel
            && panel.FirstVisibleIndex >= 0
            && panel.LastVisibleIndex >= panel.FirstVisibleIndex)
        {
            minIdx = Math.Clamp(panel.FirstVisibleIndex, 0, source.Count - 1);
            maxIdx = Math.Clamp(panel.LastVisibleIndex, minIdx, source.Count - 1);

            for (var i = minIdx; i <= maxIdx; i++)
            {
                var entry = source[i];
                var mhn = getMhn(entry);
                if (canFetch(entry) && !string.IsNullOrEmpty(mhn))
                    visible.Add(mhn);
            }
        }
        else
        {
            minIdx = int.MaxValue;
            maxIdx = -1;

            foreach (var (entry, idx) in realized)
            {
                if (idx < 0 || idx >= source.Count)
                    continue;

                if (idx < minIdx) minIdx = idx;
                if (idx > maxIdx) maxIdx = idx;

                var mhn = getMhn(entry);
                if (canFetch(entry) && !string.IsNullOrEmpty(mhn))
                    visible.Add(mhn);
            }

            if (maxIdx < 0)
            {
                minIdx = 0;
                maxIdx = Math.Min(source.Count - 1, FallbackVisibleCount - 1);
                for (var i = minIdx; i <= maxIdx; i++)
                {
                    var entry = source[i];
                    var mhn = getMhn(entry);
                    if (canFetch(entry) && !string.IsNullOrEmpty(mhn))
                        visible.Add(mhn);
                }
            }
        }

        var start = Math.Max(0, minIdx - PrefetchBufferSize);
        var end = Math.Min(source.Count - 1, maxIdx + PrefetchBufferSize);
        for (var i = start; i <= end; i++)
        {
            var entry = source[i];
            var mhn = getMhn(entry);
            if (canFetch(entry) && !string.IsNullOrEmpty(mhn) && !visible.Contains(mhn))
                prefetch.Add(mhn);
        }
    }

    private void EnsureScrollViewersAttached()
    {
        if (_itemsScrollViewer is null)
        {
            _itemsScrollViewer = FindDescendant<ScrollViewer>(_itemsListView);
            if (_itemsScrollViewer is not null)
                _itemsScrollViewer.ViewChanged += ScrollViewer_ViewChanged;
        }

        if (_groupsScrollViewer is null)
        {
            _groupsScrollViewer = FindDescendant<ScrollViewer>(_groupsListView);
            if (_groupsScrollViewer is not null)
                _groupsScrollViewer.ViewChanged += ScrollViewer_ViewChanged;
        }
    }

    private void DetachScrollViewers()
    {
        if (_itemsScrollViewer is not null)
        {
            _itemsScrollViewer.ViewChanged -= ScrollViewer_ViewChanged;
            _itemsScrollViewer = null;
        }

        if (_groupsScrollViewer is not null)
        {
            _groupsScrollViewer.ViewChanged -= ScrollViewer_ViewChanged;
            _groupsScrollViewer = null;
        }
    }

    private void ScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        ScheduleUpdate();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;

            var nested = FindDescendant<T>(child);
            if (nested is not null)
                return nested;
        }

        return null;
    }
}
