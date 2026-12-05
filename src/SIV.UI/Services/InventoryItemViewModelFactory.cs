using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.UI.ViewModels;

namespace SIV.UI.Services;

public static class InventoryItemViewModelFactory
{
    public static Dictionary<uint, string> BuildIconMap(IEnumerable<InventoryItem> items)
    {
        var map = new Dictionary<uint, string>();
        foreach (var item in items)
        {
            if (!string.IsNullOrEmpty(item.IconUrl) && !map.ContainsKey(item.DefIndex))
                map[item.DefIndex] = item.IconUrl;
        }

        return map;
    }

    public static InventoryItemViewModel CreateViewModel(
        InventoryItem item,
        IItemDefinitionProvider? provider,
        IReadOnlyDictionary<uint, string> iconByDefIndex)
    {
        var vm = new InventoryItemViewModel(item);
        if (provider is not null)
            PopulateItemMetadata(vm, item, provider, iconByDefIndex);
        return vm;
    }

    public static bool ResolveOriginIcons(
        IReadOnlyList<ItemOriginInfo> origins,
        IReadOnlyDictionary<uint, string> iconByDefIndex,
        IItemDefinitionProvider? provider = null)
    {
        var updated = false;

        foreach (var origin in origins)
        {
            if (!string.IsNullOrEmpty(origin.IconUrl))
                continue;

            if (origin.DefIndex > 0 && iconByDefIndex.TryGetValue((uint)origin.DefIndex, out var url) && !string.IsNullOrEmpty(url))
            {
                origin.IconUrl = url;
                updated = true;
                continue;
            }

            if (provider is not null && !string.IsNullOrEmpty(origin.Name))
            {
                var hash = provider.ResolveIconHash(origin.Name);
                if (!string.IsNullOrEmpty(hash))
                {
                    origin.IconUrl = hash;
                    updated = true;
                    continue;
                }
            }

            if (origin.DefIndex > 0 && provider is not null)
            {
                var fallback = provider.GetItemIconPath((uint)origin.DefIndex, 0);
                if (!string.IsNullOrEmpty(fallback))
                {
                    origin.IconUrl = fallback;
                    updated = true;
                }
            }
        }

        return updated;
    }

    public static void PopulateStickerCards(
        InventoryItemViewModel vm,
        InventoryItem item,
        IItemDefinitionProvider provider)
    {
        var cards = new List<StickerCardInfo>();
        foreach (var s in item.Stickers)
        {
            cards.Add(new StickerCardInfo
            {
                Name = s.Name,
                IconUrl = provider.GetStickerIconUrl(s.StickerId),
                Wear = s.Wear
            });
        }

        if (item.Keychain is not null)
        {
            cards.Add(new StickerCardInfo
            {
                Name = item.Keychain.Name,
                IconUrl = provider.GetKeychainIconUrl(item.Keychain.KeychainId),
                IsKeychain = true
            });
        }

        if (cards.Count > 0)
            vm.StickerCards = cards;
    }

    public static void PopulateItemMetadata(
        InventoryItemViewModel vm,
        InventoryItem item,
        IItemDefinitionProvider provider,
        IReadOnlyDictionary<uint, string> iconByDefIndex)
    {
        vm.Origins = provider.GetItemOrigins(
            item.PaintIndex,
            item.DefIndex,
            item.Stickers.Count > 0 ? item.Stickers[0].StickerId : 0);
        ResolveOriginIcons(vm.Origins, iconByDefIndex, provider);
        PopulateStickerCards(vm, item, provider);
        vm.ContainerDrops = provider.GetContainerDrops(item.DefIndex);
    }
}
