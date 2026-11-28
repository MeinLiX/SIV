using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.UI.Services;
using SIV.UI.ViewModels;
using Xunit;

namespace SIV.Tests.UI;

public class SortHelperTests
{
    private static InventoryItemViewModel CreateItem(
        ulong id,
        string name,
        string baseName = "",
        ItemRarity rarity = ItemRarity.Consumer,
        decimal? priceUsd = null,
        float paintWear = 0f,
        int acquiredOrder = 0)
    {
        var item = new InventoryItem
        {
            Id = id,
            Name = name,
            BaseName = string.IsNullOrEmpty(baseName) ? name : baseName,
            Rarity = rarity,
            PaintWear = paintWear,
            AcquiredOrder = acquiredOrder
        };
        var vm = new InventoryItemViewModel(item)
        {
            PriceUsd = priceUsd
        };
        return vm;
    }

    [Fact]
    public void SortItems_ByName_AscendingAndDescending_UsesCaseInsensitiveOrder()
    {
        var items = new[]
        {
            CreateItem(1, "zeta"),
            CreateItem(2, "Alpha"),
            CreateItem(3, "beta")
        };

        var asc = SortHelper.SortItems(items, new SortState { Field = SortField.Name, Direction = SortDirection.Ascending })
            .Select(i => i.Name)
            .ToList();
        var desc = SortHelper.SortItems(items, new SortState { Field = SortField.Name, Direction = SortDirection.Descending })
            .Select(i => i.Name)
            .ToList();

        Assert.Equal(["Alpha", "beta", "zeta"], asc);
        Assert.Equal(["zeta", "beta", "Alpha"], desc);
    }

    [Fact]
    public void SortItems_ByNewest_PrefersAcquiredOrderThenId_WithNameTieBreaker()
    {
        var items = new[]
        {
            CreateItem(100, "B Item", acquiredOrder: 5),
            CreateItem(200, "A Item", acquiredOrder: 5),
            CreateItem(50, "C Item", acquiredOrder: 10),
            CreateItem(300, "D Item", acquiredOrder: 0) // NewestSortKey = 300
        };

        var desc = SortHelper.SortItems(items, new SortState { Field = SortField.Newest, Direction = SortDirection.Descending })
            .Select(i => i.Name)
            .ToList();

        Assert.Equal(["D Item", "C Item", "A Item", "B Item"], desc);
    }

    [Fact]
    public void SortItems_ByRarity_OrdersByEnumValueAndTieBreaksByName()
    {
        var items = new[]
        {
            CreateItem(1, "Covert B", rarity: ItemRarity.Covert),
            CreateItem(2, "MilSpec", rarity: ItemRarity.MilSpec),
            CreateItem(3, "Covert A", rarity: ItemRarity.Covert)
        };

        var desc = SortHelper.SortItems(items, new SortState { Field = SortField.Rarity, Direction = SortDirection.Descending })
            .Select(i => i.Name)
            .ToList();

        Assert.Equal(["Covert A", "Covert B", "MilSpec"], desc);
    }

    [Fact]
    public void SortItems_ByType_OrdersByBaseName()
    {
        var items = new[]
        {
            CreateItem(1, "M4A4 | Asiimov", baseName: "M4A4"),
            CreateItem(2, "AK-47 | Redline", baseName: "AK-47"),
            CreateItem(3, "AWP | Dragon Lore", baseName: "AWP")
        };

        var asc = SortHelper.SortItems(items, new SortState { Field = SortField.Type, Direction = SortDirection.Ascending })
            .Select(i => i.BaseName)
            .ToList();

        Assert.Equal(["AK-47", "AWP", "M4A4"], asc);
    }

    [Fact]
    public void SortItems_ByPrice_TreatsNullAsZero()
    {
        var items = new[]
        {
            CreateItem(1, "Unknown", priceUsd: null),
            CreateItem(2, "Expensive", priceUsd: 25.50m),
            CreateItem(3, "Cheap", priceUsd: 0.03m)
        };

        var desc = SortHelper.SortItems(items, new SortState { Field = SortField.Price, Direction = SortDirection.Descending })
            .Select(i => i.Name)
            .ToList();

        var asc = SortHelper.SortItems(items, new SortState { Field = SortField.Price, Direction = SortDirection.Ascending })
            .Select(i => i.Name)
            .ToList();

        Assert.Equal(["Expensive", "Cheap", "Unknown"], desc);
        Assert.Equal(["Unknown", "Cheap", "Expensive"], asc);
    }

    [Fact]
    public void SortItems_ByFloat_OrdersByPaintWear()
    {
        var items = new[]
        {
            CreateItem(1, "BS", paintWear: 0.72f),
            CreateItem(2, "FN", paintWear: 0.01f),
            CreateItem(3, "MW", paintWear: 0.09f)
        };

        var asc = SortHelper.SortItems(items, new SortState { Field = SortField.Float, Direction = SortDirection.Ascending })
            .Select(i => i.Name)
            .ToList();

        Assert.Equal(["FN", "MW", "BS"], asc);
    }

    [Fact]
    public void SortGroups_ByQuantityPriceRarityNewestAndEmptyGroups_HandledSafely()
    {
        var g1 = new InventoryGroupViewModel([
            CreateItem(1, "Sticker A", baseName: "Sticker A", rarity: ItemRarity.MilSpec, acquiredOrder: 2, paintWear: 0.1f),
            CreateItem(2, "Sticker A", baseName: "Sticker A", rarity: ItemRarity.MilSpec, acquiredOrder: 10, paintWear: 0.2f)
        ]);
        g1.UpdatePrice(1.00m); // total 2.00

        var g2 = new InventoryGroupViewModel([
            CreateItem(3, "Knife B", baseName: "Karambit", rarity: ItemRarity.Covert, acquiredOrder: 5, paintWear: 0.02f)
        ]);
        g2.UpdatePrice(500.00m); // total 500.00

        var emptyGroup = new InventoryGroupViewModel([]) { Name = "Empty" };

        var groups = new[] { g1, g2, emptyGroup };

        var byQty = SortHelper.SortGroups(groups, new SortState { Field = SortField.Quantity, Direction = SortDirection.Descending })
            .Select(g => g.Name).ToList();
        Assert.Equal(["Sticker A", "Karambit", "Empty"], byQty);

        var byPrice = SortHelper.SortGroups(groups, new SortState { Field = SortField.Price, Direction = SortDirection.Descending })
            .Select(g => g.Name).ToList();
        Assert.Equal(["Karambit", "Sticker A", "Empty"], byPrice);

        var byNewest = SortHelper.SortGroups(groups, new SortState { Field = SortField.Newest, Direction = SortDirection.Descending })
            .Select(g => g.Name).ToList();
        Assert.Equal(["Sticker A", "Karambit", "Empty"], byNewest);

        var byRarity = SortHelper.SortGroups(groups, new SortState { Field = SortField.Rarity, Direction = SortDirection.Descending })
            .Select(g => g.Name).ToList();
        Assert.Equal(["Karambit", "Sticker A", "Empty"], byRarity);

        var byFloat = SortHelper.SortGroups(groups, new SortState { Field = SortField.Float, Direction = SortDirection.Descending })
            .Select(g => g.Name).ToList();
        Assert.Equal(["Sticker A", "Karambit", "Empty"], byFloat);
    }
}
