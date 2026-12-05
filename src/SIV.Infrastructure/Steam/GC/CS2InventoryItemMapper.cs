using Microsoft.Extensions.Logging;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Infrastructure.Protos;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Maps decoded CS2 <see cref="CSOEconItem"/> protobufs and their binary attributes
/// (paint kits, 5 sticker slots, keychains/display-case charms, Trade Protection attr 312,
/// graffiti uses/tints, casket membership) into domain <see cref="InventoryItem"/> objects.
/// </summary>
public sealed class CS2InventoryItemMapper
{
    private sealed class StickerBuilder(int slot)
    {
        public int Slot { get; } = slot;
        public int StickerId { get; set; }
        public float Wear { get; set; }
        public float Scale { get; set; }
        public float Rotation { get; set; }
        public float OffsetX { get; set; }
        public float OffsetY { get; set; }
        public int Schema { get; set; }
    }

    private sealed class KeychainBuilder
    {
        public int KeychainId { get; set; }
        public float OffsetX { get; set; }
        public float OffsetY { get; set; }
        public float OffsetZ { get; set; }
        public int Seed { get; set; }
        public int HighlightId { get; set; }
        public int StickerId { get; set; }
    }

    private readonly IItemDefinitionProvider? _itemDefs;
    private readonly ILogger _logger;

    public CS2InventoryItemMapper(IItemDefinitionProvider? itemDefs, ILogger logger)
    {
        _itemDefs = itemDefs;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public InventoryItem MapToInventoryItem(CSOEconItem proto)
    {
        float paintWear = 0;
        int paintSeed = 0;
        int paintIndex = 0;
        int casketItemCount = 0;
        bool isCasket = false;
        bool isTemporaryTradeLock = false;
        bool hadTradeLockAttribute = false;
        bool hasKillEater = false;
        bool cannotTrade = false;
        DateTimeOffset? tradeLockExpiresAt = null;
        int? graffitiUsesRemaining = null;
        int graffitiTintId = 0;
        StickerBuilder[]? stickerSlots = null;
        KeychainBuilder? keychain = null;

        foreach (var attr in proto.Attribute)
        {
            if (TryMapStickerAttribute(attr, ref stickerSlots))
                continue;

            switch (attr.DefIndex)
            {
                case 2:
                    if (ReadAttributeInt32(attr) != 0)
                        cannotTrade = true;
                    break;
                case 6:
                    paintIndex = (int)ReadAttributeFloat(attr);
                    break;
                case 8:
                    paintWear = ReadAttributeFloat(attr);
                    break;
                case 7:
                    paintSeed = (int)ReadAttributeFloat(attr);
                    break;
                case 80:
                    hasKillEater = true;
                    break;
                case 270:
                    casketItemCount = ReadAttributeInt32(attr);
                    isCasket = true;
                    break;
                case 299:
                    (keychain ??= new KeychainBuilder()).KeychainId = ReadAttributeInt32(attr);
                    break;
                case 300:
                    (keychain ??= new KeychainBuilder()).OffsetX = ReadAttributeFloat(attr);
                    break;
                case 301:
                    (keychain ??= new KeychainBuilder()).OffsetY = ReadAttributeFloat(attr);
                    break;
                case 302:
                    (keychain ??= new KeychainBuilder()).OffsetZ = ReadAttributeFloat(attr);
                    break;
                case 306:
                    (keychain ??= new KeychainBuilder()).Seed = ReadAttributeInt32(attr);
                    break;
                case 314:
                    (keychain ??= new KeychainBuilder()).HighlightId = ReadAttributeInt32(attr);
                    break;
                case 321:
                    (keychain ??= new KeychainBuilder()).StickerId = ReadAttributeInt32(attr);
                    break;
                case 322:
                    keychain ??= new KeychainBuilder();
                    if (keychain.KeychainId <= 0)
                        keychain.KeychainId = ReadAttributeInt32(attr);
                    break;
                case 75:
                case 312:
                    var tradableAfterSec = (long)(uint)ReadAttributeInt32(attr);
                    hadTradeLockAttribute = true;
                    if (tradableAfterSec > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    {
                        isTemporaryTradeLock = true;
                        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(tradableAfterSec);
                        if (tradeLockExpiresAt is null || expiresAt > tradeLockExpiresAt.Value)
                            tradeLockExpiresAt = expiresAt;
                    }
                    break;
                case 232:
                    graffitiUsesRemaining = ReadAttributeInt32(attr);
                    break;
                case 233:
                    graffitiTintId = ReadAttributeInt32(attr);
                    break;
            }
        }

        var defIndex = (uint)proto.DefIndex;
        var baseName = _itemDefs?.GetItemName(defIndex) ?? $"Item #{defIndex}";
        string skinName;

        var stickerKitId = stickerSlots?[0]?.StickerId ?? 0;
        var itemStickerKitId = IsStickerTypeItem(defIndex) ? stickerKitId : 0;
        var attachedKeychainId = keychain?.KeychainId ?? 0;
        var itemKeychainId = defIndex == 1355 ? attachedKeychainId : 0;
        if (itemKeychainId > 0)
            skinName = _itemDefs?.GetKeychainName(itemKeychainId) ?? $"#{itemKeychainId}";
        else if (paintIndex == 0 && itemStickerKitId > 0)
            skinName = _itemDefs?.GetStickerKitName(itemStickerKitId) ?? $"#{itemStickerKitId}";
        else
            skinName = _itemDefs?.GetPaintKitName(paintIndex) ?? string.Empty;

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Item {Id}: DefIndex={DefIndex}, PaintIndex={PaintIndex}, StickerKit={StickerKit}, KeychainId={KeychainId}, SkinName='{SkinName}', BaseName='{BaseName}'",
                proto.Id, defIndex, paintIndex, stickerKitId, attachedKeychainId, skinName, baseName);
        }

        var effectiveQuality = (hasKillEater && proto.Quality != 12) ? 9 : proto.Quality;
        var marketHashName = _itemDefs?.GetMarketHashName(
            defIndex, paintIndex, paintWear, itemStickerKitId, itemKeychainId, graffitiTintId, effectiveQuality)
            ?? string.Empty;
        var itemName = BuildDisplayName(baseName, skinName);
        var resolvedStickers = stickerSlots is not null && CanHaveStickers(defIndex, paintIndex) ? ResolveStickers(stickerSlots) : [];
        var resolvedKeychain = keychain is not null ? ResolveKeychain(keychain) : null;
        var isNonMarketable = cannotTrade || IsItemNonMarketable(defIndex, paintIndex, effectiveQuality, isCasket);

        return new InventoryItem
        {
            Id = proto.Id,
            OriginalId = proto.OriginalId,
            InventoryPosition = proto.Inventory,
            DefIndex = defIndex,
            BaseName = baseName,
            CustomName = proto.CustomName ?? string.Empty,
            CustomDescription = proto.CustomDesc ?? string.Empty,
            Quality = effectiveQuality,
            Rarity = (ItemRarity)proto.Rarity,
            Exterior = GetExterior(paintWear),
            PaintIndex = paintIndex,
            SkinName = skinName,
            PaintWear = paintWear,
            PaintSeed = paintSeed,
            Stickers = resolvedStickers,
            Keychain = resolvedKeychain,
            IsCasket = isCasket,
            CasketItemCount = casketItemCount,
            IconUrl = _itemDefs?.GetItemIconPath(defIndex, paintIndex, itemStickerKitId, itemKeychainId, graffitiTintId) ?? string.Empty,
            Name = itemName,
            GroupKey = BuildGroupKey(defIndex, paintIndex, paintWear, isCasket, stickerKitId, itemKeychainId, effectiveQuality, graffitiTintId),
            MarketHashName = string.IsNullOrWhiteSpace(marketHashName) ? BuildDisplayName(baseName, skinName) : marketHashName,
            Tradable = false,
            Marketable = false,
            IsTemporaryTradeLock = isTemporaryTradeLock,
            TradeLockExpiresAt = tradeLockExpiresAt,
            CanFetchMarketPrice = !isNonMarketable && hadTradeLockAttribute,
            IsGraffiti = defIndex is 1348 or 1349,
            GraffitiUsesRemaining = graffitiUsesRemaining,
            GraffitiTintId = graffitiTintId,
            RarityColor = _itemDefs?.GetRarityColor(proto.Rarity) ?? string.Empty,
            QualityColor = _itemDefs?.GetQualityColor(effectiveQuality) ?? string.Empty,
            Origin = (int)proto.Origin
        };
    }

    public bool IsItemNonMarketable(uint defIndex, int paintIndex, int quality, bool isCasket)
    {
        if (_itemDefs is not null)
            return _itemDefs.IsKnownNonMarketable(defIndex, paintIndex, quality, isCasket);

        return isCasket
            || defIndex is 1201 or 1349 or 42 or 59 or (>= 43 and <= 49) or 5028 or 5029
            || (paintIndex == 0 && defIndex is >= 1 and <= 64);
    }

    public static void ApplyAcquiredOrder(List<InventoryItem> items)
    {
        var rankedItems = items
            .Select((item, index) => new { item, index })
            .OrderByDescending(x => GetNewestRank(x.item))
            .ThenBy(x => x.index)
            .ToList();

        for (var i = 0; i < rankedItems.Count; i++)
            rankedItems[i].item.AcquiredOrder = rankedItems.Count - i;
    }

    public static ItemExterior GetExterior(float wear) => wear switch
    {
        0 => ItemExterior.None,
        < 0.07f => ItemExterior.FactoryNew,
        < 0.15f => ItemExterior.MinimalWear,
        < 0.38f => ItemExterior.FieldTested,
        < 0.45f => ItemExterior.WellWorn,
        _ => ItemExterior.BattleScarred
    };

    public static string BuildGroupKey(
        uint defIndex,
        int paintIndex,
        float paintWear,
        bool isCasket,
        int stickerKitId = 0,
        int keychainId = 0,
        int quality = 0,
        int graffitiTintId = 0)
    {
        if (isCasket)
            return $"casket:{defIndex}";

        return $"{defIndex}:{paintIndex}:{(int)GetExterior(paintWear)}:{stickerKitId}:{keychainId}:{quality}:{graffitiTintId}";
    }

    public static bool IsContainedInCasket(CSOEconItem item)
        => item.Attribute.Any(static a => a.DefIndex == 272);

    public static ulong GetCasketIdFromAttributes(CSOEconItem item)
    {
        uint low = 0, high = 0;
        foreach (var attr in item.Attribute)
        {
            if (attr.DefIndex == 272)
                low = (uint)ReadAttributeInt32(attr);
            else if (attr.DefIndex == 273)
                high = (uint)ReadAttributeInt32(attr);
        }
        return ((ulong)high << 32) | low;
    }

    public static bool HasCannotTradeAttribute(CSOEconItem item)
    {
        foreach (var attr in item.Attribute)
        {
            if (attr.DefIndex == 2 && ReadAttributeInt32(attr) != 0)
                return true;
        }
        return false;
    }

    private List<InventorySticker> ResolveStickers(StickerBuilder[] stickerSlots)
    {
        var stickers = new List<InventorySticker>();

        for (var i = 0; i < stickerSlots.Length; i++)
        {
            var slot = stickerSlots[i];
            if (slot is null || slot.StickerId <= 0)
                continue;

            var name = _itemDefs?.GetStickerKitName(slot.StickerId) ?? $"Sticker #{slot.StickerId}";
            stickers.Add(new InventorySticker
            {
                Slot = slot.Slot,
                StickerId = slot.StickerId,
                Name = name,
                Wear = slot.Wear,
                Scale = slot.Scale,
                Rotation = slot.Rotation,
                OffsetX = slot.OffsetX,
                OffsetY = slot.OffsetY,
                Schema = slot.Schema
            });
        }

        return stickers;
    }

    private InventoryKeychain? ResolveKeychain(KeychainBuilder source)
    {
        if (source.KeychainId <= 0)
            return null;

        return new InventoryKeychain
        {
            KeychainId = source.KeychainId,
            Name = _itemDefs?.GetKeychainName(source.KeychainId) ?? $"Keychain #{source.KeychainId}",
            OffsetX = source.OffsetX,
            OffsetY = source.OffsetY,
            OffsetZ = source.OffsetZ,
            Seed = source.Seed,
            HighlightId = source.HighlightId,
            StickerId = source.StickerId,
            StickerName = source.StickerId > 0
                ? _itemDefs?.GetStickerKitName(source.StickerId) ?? $"Sticker #{source.StickerId}"
                : string.Empty
        };
    }

    private static ulong GetNewestRank(InventoryItem item)
    {
        var assetRank = Math.Max(item.Id, item.OriginalId);
        return assetRank > 0 ? assetRank : item.InventoryPosition;
    }

    private static string BuildDisplayName(string baseName, string skinName)
        => string.IsNullOrWhiteSpace(skinName) ? baseName : $"{baseName} | {skinName}";

    private static bool TryMapStickerAttribute(CSOEconItemAttribute attr, ref StickerBuilder[]? stickerSlots)
    {
        var defIndex = attr.DefIndex;

        // Fast-path range check across all 5 CS2 sticker slots (0..4) so non-sticker attributes never loop or allocate.
        if (defIndex is >= 113 and <= 132)
        {
            var offset = (int)(defIndex - 113);
            var slot = offset / 4;
            var field = offset % 4;
            var target = GetOrCreateStickerSlot(ref stickerSlots, slot);
            switch (field)
            {
                case 0: target.StickerId = ReadAttributeInt32(attr); return true;
                case 1: target.Wear = ReadAttributeFloat(attr); return true;
                case 2: target.Scale = ReadAttributeFloat(attr); return true;
                case 3: target.Rotation = ReadAttributeFloat(attr); return true;
            }
        }
        else if (defIndex is >= 278 and <= 287)
        {
            var offset = (int)(defIndex - 278);
            var slot = offset / 2;
            var target = GetOrCreateStickerSlot(ref stickerSlots, slot);
            if ((offset & 1) == 0)
                target.OffsetX = ReadAttributeFloat(attr);
            else
                target.OffsetY = ReadAttributeFloat(attr);
            return true;
        }
        else if (defIndex is >= 290 and <= 294)
        {
            var slot = (int)(defIndex - 290);
            var target = GetOrCreateStickerSlot(ref stickerSlots, slot);
            target.Schema = ReadAttributeInt32(attr);
            return true;
        }

        return false;
    }

    private static StickerBuilder GetOrCreateStickerSlot(ref StickerBuilder[]? stickerSlots, int slot)
    {
        stickerSlots ??= new StickerBuilder[5];
        return stickerSlots[slot] ??= new StickerBuilder(slot);
    }

    private static float ReadAttributeFloat(CSOEconItemAttribute attr)
    {
        if (attr.ValueBytes.Length >= 4)
            return BitConverter.ToSingle(attr.ValueBytes, 0);

        if (attr.Value != 0)
            return BitConverter.Int32BitsToSingle(unchecked((int)attr.Value));

        return 0;
    }

    private static int ReadAttributeInt32(CSOEconItemAttribute attr)
    {
        if (attr.ValueBytes.Length >= 4)
            return (int)BitConverter.ToUInt32(attr.ValueBytes, 0);

        return (int)attr.Value;
    }

    private static bool IsStickerTypeItem(uint defIndex) =>
        defIndex is 1209 or 1348 or 1349 or 4609;

    private static bool CanHaveStickers(uint defIndex, int paintIndex) =>
        IsStickerTypeItem(defIndex)
        || paintIndex > 0
        || defIndex is (>= 1 and <= 64) or (>= 500 and <= 526);
}
