using SIV.Domain.Entities;

namespace SIV.Application.Interfaces;

public interface IItemDefinitionProvider
{
    uint AppId { get; }
    string? GetMarketHashName(uint defIndex, int paintIndex, float paintWear, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0);
    string? GetItemName(uint defIndex);
    string? GetItemIconPath(uint defIndex, int paintIndex, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0);
    string? GetPaintKitName(int paintIndex);
    string? GetStickerKitName(int stickerKitId);
    string? GetKeychainName(int keychainId);
    string? GetGraffitiTintName(int tintId);
    string? GetRarityColor(int rarity);
    string? GetQualityColor(int quality);
    string? GetStickerIconUrl(int stickerKitId);
    string? GetKeychainIconUrl(int keychainId);
    IReadOnlyList<ItemOriginInfo> GetItemOrigins(int paintIndex, uint defIndex, int stickerKitId = 0);
    IReadOnlyList<ContainerDropInfo> GetContainerDrops(uint defIndex);
    IReadOnlyList<WeaponInfo> GetSkinnableWeapons();
    IReadOnlyList<PaintKitInfo> GetPaintKitsForWeapon(uint defIndex);
    void PopulateIconCache(IReadOnlyDictionary<string, string> iconsByMarketHashName);
    string? ResolveIconHash(string marketHashName);

    string? GetMarketHashName(
        uint defIndex,
        int paintIndex,
        float paintWear,
        int stickerKitId,
        int keychainId,
        int graffitiTintId,
        int quality)
        => GetMarketHashName(defIndex, paintIndex, paintWear, stickerKitId, keychainId, graffitiTintId);

    bool IsKnownNonMarketable(uint defIndex, int paintIndex, int quality, bool isCasket)
        => isCasket
            || defIndex is 1201 or 1349 or 42 or 59 or (>= 43 and <= 49) or 5028 or 5029
            || (paintIndex == 0 && defIndex is >= 1 and <= 64);

    Task EnsureIconsLoadedAsync(CancellationToken ct = default)
        => Task.CompletedTask;
}
