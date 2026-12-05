using SIV.Application.DTOs;
using SIV.UI.ViewModels;

namespace SIV.UI.Services;

public sealed class PriceIndexStore
{
    private Dictionary<string, List<InventoryItemViewModel>> _itemsByMhn = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<InventoryGroupViewModel>> _groupsByMhn = new(StringComparer.OrdinalIgnoreCase);

    public int IndexedItemNameCount => _itemsByMhn.Count;
    public int IndexedGroupNameCount => _groupsByMhn.Count;

    public void Rebuild(
        IEnumerable<InventoryItemViewModel> items,
        IEnumerable<InventoryGroupViewModel> groups)
    {
        var itemsMap = new Dictionary<string, List<InventoryItemViewModel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.MarketHashName))
                continue;

            if (!itemsMap.TryGetValue(item.MarketHashName, out var list))
            {
                list = [];
                itemsMap[item.MarketHashName] = list;
            }
            list.Add(item);
        }

        var groupsMap = new Dictionary<string, List<InventoryGroupViewModel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (string.IsNullOrEmpty(group.MarketHashName))
                continue;

            if (!groupsMap.TryGetValue(group.MarketHashName, out var list))
            {
                list = [];
                groupsMap[group.MarketHashName] = list;
            }
            list.Add(group);
        }

        _itemsByMhn = itemsMap;
        _groupsByMhn = groupsMap;
    }

    public void Clear()
    {
        _itemsByMhn = new(StringComparer.OrdinalIgnoreCase);
        _groupsByMhn = new(StringComparer.OrdinalIgnoreCase);
    }

    public static List<string> GetFetchableMarketNames(IEnumerable<InventoryItemViewModel> items)
    {
        return items
            .Where(i => i.CanFetchPrice && !string.IsNullOrEmpty(i.MarketHashName))
            .Select(i => i.MarketHashName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void SetLoadingState(string marketHashName, bool isLoading, bool onlyIfUnpriced = false)
    {
        if (string.IsNullOrEmpty(marketHashName))
            return;

        if (_itemsByMhn.TryGetValue(marketHashName, out var matchedItems))
        {
            foreach (var item in matchedItems)
            {
                if (!item.CanFetchPrice)
                    continue;
                if (onlyIfUnpriced && (item.PriceUsd.HasValue || item.IsPriceUnavailable))
                    continue;
                item.IsPriceLoading = isLoading;
            }
        }

        if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
        {
            foreach (var group in matchedGroups)
            {
                if (!group.CanFetchPrice)
                    continue;
                if (onlyIfUnpriced && (group.UnitPriceUsd.HasValue || group.IsPriceUnavailable))
                    continue;
                group.IsPriceLoading = isLoading;
            }
        }
    }

    public bool PropagatePriceResult(PriceResult result)
    {
        var marketHashName = result.MarketHashName;
        if (string.IsNullOrEmpty(marketHashName))
            return false;

        var summaryAffected = false;

        if (result.PriceUSD is { } price)
        {
            if (_itemsByMhn.TryGetValue(marketHashName, out var matchedItems))
            {
                foreach (var item in matchedItems)
                {
                    item.PriceUsd = price;
                    item.PriceUpdatedAt = result.UpdatedAt;
                    item.IsPriceUnavailable = false;
                    item.IsPriceLoading = false;
                }
                summaryAffected = true;
            }

            if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
            {
                foreach (var group in matchedGroups)
                    group.UpdatePrice(price, result.UpdatedAt, isUnavailable: false);
                summaryAffected = true;
            }
        }
        else if (result.IsUnavailable)
        {
            if (_itemsByMhn.TryGetValue(marketHashName, out var matchedItems))
            {
                foreach (var item in matchedItems)
                {
                    if (!item.PriceUsd.HasValue)
                        item.IsPriceUnavailable = true;
                    item.IsPriceLoading = false;
                }
            }

            if (_groupsByMhn.TryGetValue(marketHashName, out var matchedGroups))
            {
                foreach (var group in matchedGroups)
                {
                    if (!group.UnitPriceUsd.HasValue)
                        group.UpdatePrice(null, result.UpdatedAt, isUnavailable: true);
                    else
                        group.IsPriceLoading = false;
                }
            }
        }
        else
        {
            SetLoadingState(marketHashName, isLoading: false);
        }

        return summaryAffected;
    }

    public bool PropagatePriceResults(IEnumerable<PriceResult> results)
    {
        var anySummaryChange = false;
        foreach (var result in results)
        {
            if (PropagatePriceResult(result))
                anySummaryChange = true;
        }

        return anySummaryChange;
    }
}
