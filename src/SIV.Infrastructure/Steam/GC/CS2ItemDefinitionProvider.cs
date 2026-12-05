using Microsoft.Extensions.Logging;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Infrastructure.Caching;
using SIV.Infrastructure.Http;
using System.Collections.Concurrent;

namespace SIV.Infrastructure.Steam.GC;

public sealed class CS2ItemDefinitionProvider : IItemDefinitionProvider, IDisposable
{
    private sealed class SchemaSnapshot
    {
        public Lazy<CS2ItemsGameSchema> Schema { get; }
        public Lazy<Dictionary<string, List<ItemOriginInfo>>> OriginMap { get; }
        public Lazy<Dictionary<string, int>> PaintIdsByInternalName { get; }
        public Lazy<Dictionary<int, IReadOnlyList<ContainerDropTemplate>>> ContainerDropMap { get; }

        public SchemaSnapshot(Func<CS2ItemsGameSchema> schemaFactory, Func<CS2ItemsGameSchema, uint, string?> getItemName)
        {
            Schema = new Lazy<CS2ItemsGameSchema>(schemaFactory, LazyThreadSafetyMode.ExecutionAndPublication);
            OriginMap = new Lazy<Dictionary<string, List<ItemOriginInfo>>>(
                () => CS2LootGraphIndex.BuildOriginMap(Schema.Value),
                LazyThreadSafetyMode.ExecutionAndPublication);
            PaintIdsByInternalName = new Lazy<Dictionary<string, int>>(
                () => CS2LootGraphIndex.BuildPaintIdsByInternalName(Schema.Value),
                LazyThreadSafetyMode.ExecutionAndPublication);
            ContainerDropMap = new Lazy<Dictionary<int, IReadOnlyList<ContainerDropTemplate>>>(
                () => CS2LootGraphIndex.BuildContainerDropMap(
                    Schema.Value,
                    PaintIdsByInternalName.Value,
                    defIdx => getItemName(Schema.Value, defIdx)),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }
    }

    public uint AppId => CS2GameDefinition.CS2AppId;

    private volatile SchemaSnapshot _snapshot;
    private readonly ConcurrentDictionary<string, string> _iconHashCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<uint, IReadOnlyList<PaintKitInfo>> _weaponPaintKitsCache = new();
    private readonly CS2IconIndex? _iconIndex;
    private readonly bool _ownsIconIndex;
    private readonly CS2SchemaAssetCache? _assetCache;
    private readonly bool _ownsAssetCache;
    private string? _resolvedSchemaPath;
    private int _disposed;

    public CS2ItemDefinitionProvider(
        ILogger<CS2ItemDefinitionProvider> logger,
        CS2IconIndex iconIndex,
        IAppPaths paths,
        SivHttpClientFactory httpFactory,
        ConditionalHttpFileCache fileCache)
    {
        _iconIndex = iconIndex ?? throw new ArgumentNullException(nameof(iconIndex));
        _ownsIconIndex = false;
        _assetCache = new CS2SchemaAssetCache(paths, httpFactory, fileCache, logger);
        _ownsAssetCache = true;

        _iconIndex.WarmUpInBackground();
        _snapshot = CreateSnapshot(() => LoadSchema(logger));
    }

    public CS2ItemDefinitionProvider(ILogger<CS2ItemDefinitionProvider> logger)
    {
        _iconIndex = new CS2IconIndex();
        _ownsIconIndex = true;
        _assetCache = null;
        _ownsAssetCache = false;

        _iconIndex.WarmUpInBackground();
        _snapshot = CreateSnapshot(() => LoadSchema(logger));
    }

    // Preserved 1-arg internal constructor for CS2ItemsGameSchemaTests reflection coverage.
    internal CS2ItemDefinitionProvider(CS2ItemsGameSchema schema)
        : this(schema, null, null)
    {
    }

    internal CS2ItemDefinitionProvider(CS2ItemsGameSchema schema, CS2IconIndex? iconIndex, string? schemaPath = null)
    {
        _iconIndex = iconIndex;
        _ownsIconIndex = false;
        _assetCache = null;
        _ownsAssetCache = false;
        _resolvedSchemaPath = schemaPath;
        _snapshot = CreateSnapshot(() => schema);
    }

    public async Task EnsureIconsLoadedAsync(CancellationToken ct = default)
    {
        if (_iconIndex is null || _iconIndex.IsLoaded)
            return;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await _iconIndex.EnsureLoadedAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    public string? GetItemName(uint defIndex)
        => GetItemNameCore(_snapshot.Schema.Value, defIndex);

    public string? GetItemIconPath(uint defIndex, int paintIndex, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0)
    {
        if (defIndex == 1355 && keychainId > 0)
            return GetKeychainIconUrl(keychainId);

        if (defIndex is 1348 or 1349 && stickerKitId > 0)
            return GetGraffitiIconUrl(defIndex, stickerKitId, graffitiTintId);

        if (paintIndex == 0 && stickerKitId > 0)
            return GetStickerIconUrl(stickerKitId);

        var mhn = GetMarketHashName(defIndex, paintIndex, 0.15f, stickerKitId, keychainId, graffitiTintId);
        if (!string.IsNullOrEmpty(mhn) && _iconHashCache.TryGetValue(mhn, out var hash))
            return hash;

        if (paintIndex > 0 && TryResolveSkinIconFromIndex(defIndex, paintIndex, out var skinIcon))
            return skinIcon;

        var itemName = GetItemName(defIndex);
        if (!string.IsNullOrEmpty(itemName) && itemName != mhn && _iconHashCache.TryGetValue(itemName, out var nameHash))
            return nameHash;

        if (paintIndex == 0 && TryResolveBaseItemIconFromIndex(defIndex, out var baseIcon))
            return baseIcon;

        if (CS2StaticCatalog.FallbackIcons.TryGetValue(defIndex, out var fallback))
            return fallback;

        return null;
    }

    public string? GetMarketHashName(uint defIndex, int paintIndex, float paintWear, int stickerKitId = 0, int keychainId = 0, int graffitiTintId = 0)
        => GetMarketHashName(defIndex, paintIndex, paintWear, stickerKitId, keychainId, graffitiTintId, quality: 0);

    public string? GetMarketHashName(uint defIndex, int paintIndex, float paintWear, int stickerKitId, int keychainId, int graffitiTintId, int quality)
    {
        if (CS2StaticCatalog.SpecialItems.TryGetValue(defIndex, out var special))
            return special;

        var weaponName = GetItemName(defIndex);
        if (string.IsNullOrWhiteSpace(weaponName))
            return null;

        var starPrefix = (CS2StaticCatalog.IsKnife(defIndex) || CS2StaticCatalog.IsGlove(defIndex))
            && !weaponName.StartsWith("★ ", StringComparison.Ordinal)
            ? "★ "
            : string.Empty;

        var allowQualityPrefix = defIndex is not (1209 or 1348 or 1349 or 4609);
        var qualityPrefix = allowQualityPrefix
            ? quality switch
            {
                9 when !weaponName.StartsWith("StatTrak™ ", StringComparison.Ordinal) => "StatTrak™ ",
                12 when !weaponName.StartsWith("Souvenir ", StringComparison.Ordinal) => "Souvenir ",
                _ => string.Empty
            }
            : string.Empty;

        var prefix = $"{starPrefix}{qualityPrefix}";

        if (defIndex == 1355 && keychainId > 0)
        {
            var keychainName = GetKeychainName(keychainId);
            return string.IsNullOrWhiteSpace(keychainName)
                ? $"{prefix}{weaponName}"
                : $"{prefix}{weaponName} | {keychainName}";
        }

        if (paintIndex == 0 && stickerKitId > 0)
        {
            var kitName = GetStickerKitName(stickerKitId);
            if (string.IsNullOrWhiteSpace(kitName))
                return $"{prefix}{weaponName}";

            var baseMhn = $"{prefix}{weaponName} | {kitName}";

            if (defIndex is 1348 or 1349 && graffitiTintId > 0)
            {
                var tintName = GetGraffitiTintName(graffitiTintId);
                if (!string.IsNullOrWhiteSpace(tintName))
                    return $"{baseMhn} ({tintName})";
            }

            return baseMhn;
        }

        if (paintIndex == 0)
            return $"{prefix}{weaponName}";

        var paintKitName = GetPaintKitName(paintIndex);
        var exterior = CS2StaticCatalog.GetExteriorString(paintWear);
        var baseName = string.IsNullOrWhiteSpace(paintKitName)
            ? $"{prefix}{weaponName}"
            : $"{prefix}{weaponName} | {paintKitName}";

        return string.IsNullOrWhiteSpace(exterior)
            ? baseName
            : $"{baseName} ({exterior})";
    }

    public bool IsKnownNonMarketable(uint defIndex, int paintIndex, int quality, bool isCasket)
    {
        if (isCasket || defIndex == 1201)
            return true;

        // Unsealed/opened graffiti (1349) cannot be marketed; only Sealed Graffiti (1348) can.
        if (defIndex == 1349)
            return true;

        // Default CT/T knives, grenades, C4, and default stock gloves.
        if (defIndex is 42 or 59 or (>= 43 and <= 49) or 5028 or 5029)
            return true;

        // Base stock weapons without a paint kit are never marketable.
        if (paintIndex == 0 && defIndex is >= 1 and <= 64)
            return true;

        // Stock/Normal quality items without a paint kit (excluding vanilla knives 500..526).
        if (quality == 0 && paintIndex == 0 && !CS2StaticCatalog.IsKnife(defIndex) && defIndex < 500)
            return true;

        // Schema-derived untradable/non-marketable definitions (medals, coins, passes, tools with "cannot trade").
        return _snapshot.Schema.Value.NonMarketableDefIndices.Contains((int)defIndex);
    }

    public string? GetPaintKitName(int paintIndex)
        => paintIndex > 0 ? _snapshot.Schema.Value.PaintKits.GetValueOrDefault(paintIndex) : null;

    public string? GetStickerKitName(int stickerKitId)
        => stickerKitId > 0 ? _snapshot.Schema.Value.StickerKits.GetValueOrDefault(stickerKitId) : null;

    public string? GetKeychainName(int keychainId)
        => keychainId > 0 ? _snapshot.Schema.Value.Keychains.GetValueOrDefault(keychainId) : null;

    public string? GetGraffitiTintName(int tintId)
        => tintId > 0 ? _snapshot.Schema.Value.GraffitiTints.GetValueOrDefault(tintId) : null;

    public string? GetRarityColor(int rarity)
    {
        if (CS2StaticCatalog.RarityColorKeys.TryGetValue(rarity, out var colorKey))
        {
            if (_snapshot.Schema.Value.RarityColors.TryGetValue(colorKey, out var hex))
                return hex;

            if (CS2StaticCatalog.FallbackRarityColors.TryGetValue(colorKey, out var fallback))
                return fallback;
        }

        return null;
    }

    public string? GetQualityColor(int quality)
    {
        if (_snapshot.Schema.Value.QualityColors.TryGetValue(quality, out var hex))
            return hex;

        return CS2StaticCatalog.FallbackQualityColors.GetValueOrDefault(quality);
    }

    public string? GetStickerIconUrl(int stickerKitId)
        => GetStickerIconUrlCore(_snapshot.Schema.Value, stickerKitId);

    private string? GetStickerIconUrlCore(CS2ItemsGameSchema schema, int stickerKitId)
    {
        if (stickerKitId <= 0)
            return null;

        var name = schema.StickerKits.GetValueOrDefault(stickerKitId);
        if (!string.IsNullOrEmpty(name))
        {
            var mhn = $"Sticker | {name}";
            if (_iconHashCache.TryGetValue(mhn, out var hash))
                return hash;
        }

        if (_iconIndex is not null
            && schema.StickerKitMaterials.TryGetValue(stickerKitId, out var material)
            && _iconIndex.TryGetStickerIconUrl(material, out var cdnUrl))
        {
            return cdnUrl;
        }

        return null;
    }

    public string? GetGraffitiIconUrl(uint defIndex, int stickerKitId, int graffitiTintId = 0)
    {
        if (stickerKitId <= 0)
            return null;

        var kitName = GetStickerKitName(stickerKitId);
        if (!string.IsNullOrEmpty(kitName))
        {
            var prefix = defIndex == 1348 ? "Sealed Graffiti" : "Graffiti";
            var baseMhn = $"{prefix} | {kitName}";

            if (graffitiTintId > 0)
            {
                var tintName = GetGraffitiTintName(graffitiTintId);
                if (!string.IsNullOrWhiteSpace(tintName))
                {
                    var tintedMhn = $"{baseMhn} ({tintName})";
                    if (_iconHashCache.TryGetValue(tintedMhn, out var tintedHash))
                        return tintedHash;
                }
            }

            if (_iconHashCache.TryGetValue(baseMhn, out var hash))
                return hash;

            foreach (var (key, value) in _iconHashCache)
            {
                if (key.StartsWith(baseMhn, StringComparison.OrdinalIgnoreCase)
                    && key.Length > baseMhn.Length
                    && key[baseMhn.Length] == ' ')
                    return value;
            }
        }

        if (_iconIndex is not null
            && _snapshot.Schema.Value.StickerKitMaterials.TryGetValue(stickerKitId, out var material)
            && _iconIndex.TryGetStickerIconUrl(material, out var cdnUrl))
        {
            return cdnUrl;
        }

        return null;
    }

    public string? GetKeychainIconUrl(int keychainId)
    {
        if (keychainId <= 0)
            return null;

        var name = GetKeychainName(keychainId);
        if (!string.IsNullOrEmpty(name))
        {
            var mhn = $"Charm | {name}";
            if (_iconHashCache.TryGetValue(mhn, out var hash))
                return hash;
        }

        if (_snapshot.Schema.Value.KeychainImagePaths.TryGetValue(keychainId, out var path)
            && _iconIndex is not null
            && _iconIndex.TryGetIconUrl(path, out var cdnUrl))
        {
            return cdnUrl;
        }

        return null;
    }

    public IReadOnlyList<ItemOriginInfo> GetItemOrigins(int paintIndex, uint defIndex, int stickerKitId = 0)
    {
        var snapshot = _snapshot;
        var schema = snapshot.Schema.Value;

        if (paintIndex == 0 && stickerKitId > 0)
        {
            if (schema.StickerKitInternalNames.TryGetValue(stickerKitId, out var stickerName))
            {
                var stickerKey = $"[{stickerName}]sticker";
                if (snapshot.OriginMap.Value.TryGetValue(stickerKey, out var stickerOrigins))
                    return stickerOrigins;
            }
            return [];
        }

        if (!schema.PaintKitInternalNames.TryGetValue(paintIndex, out var paintKitName))
            return [];

        if (!CS2StaticCatalog.WeaponEntityNames.TryGetValue(defIndex, out var weaponName))
            return [];

        var skinKey = $"[{paintKitName}]{weaponName}";
        return snapshot.OriginMap.Value.TryGetValue(skinKey, out var origins) ? origins : [];
    }

    public IReadOnlyList<ContainerDropInfo> GetContainerDrops(uint defIndex)
    {
        var snapshot = _snapshot;
        if (!snapshot.ContainerDropMap.Value.TryGetValue((int)defIndex, out var templates))
            return [];

        // Materialize fresh ContainerDropInfo instances so concurrent callers never race on shared
        // objects and late-loaded CS2IconIndex data immediately resolves missing drop icons.
        var results = new List<ContainerDropInfo>(templates.Count);
        foreach (var template in templates)
        {
            results.Add(new ContainerDropInfo
            {
                Name = template.Name,
                Subtitle = template.Subtitle,
                MarketHashName = template.MarketHashName,
                IconUrl = ResolveDropIcon(snapshot.Schema.Value, template)
            });
        }

        return results;
    }

    public IReadOnlyList<WeaponInfo> GetSkinnableWeapons()
        => CS2StaticCatalog.SkinnableDefIndices
            .Where(CS2StaticCatalog.WeaponNames.ContainsKey)
            .Select(static d => new WeaponInfo(d, CS2StaticCatalog.WeaponNames[d]))
            .OrderBy(static w => w.Name)
            .ToList();

    public IReadOnlyList<PaintKitInfo> GetPaintKitsForWeapon(uint defIndex)
        => _weaponPaintKitsCache.GetOrAdd(defIndex, ComputePaintKitsForWeapon);

    public void PopulateIconCache(IReadOnlyDictionary<string, string> iconsByMarketHashName)
    {
        foreach (var (mhn, hash) in iconsByMarketHashName)
        {
            if (!string.IsNullOrEmpty(hash))
                _iconHashCache.TryAdd(mhn, hash);
        }
    }

    public string? ResolveIconHash(string marketHashName)
        => !string.IsNullOrEmpty(marketHashName) ? _iconHashCache.GetValueOrDefault(marketHashName) : null;

    internal void ReloadWithLocalization(string localizationPath, ILogger? logger = null)
    {
        var path = _resolvedSchemaPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return;

        try
        {
            var refreshed = CS2ItemsGameSchema.Load(
                path,
                _assetCache ?? CS2SchemaAssetCache.Shared,
                localizationPath,
                allowBackgroundRefresh: false);

            // Atomic single-reference swap prevents readers from observing mixed schema/index generations.
            _snapshot = CreateSnapshot(() => refreshed);
            _weaponPaintKitsCache.Clear();
            logger?.LogInformation("Reloaded CS2 schema with refreshed localization from {LocPath}", localizationPath);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed to reload CS2 schema with refreshed localization");
        }
    }

    private static SchemaSnapshot CreateSnapshot(Func<CS2ItemsGameSchema> schemaFactory)
        => new(schemaFactory, GetItemNameCore);

    private static string? GetItemNameCore(CS2ItemsGameSchema schema, uint defIndex)
    {
        if (CS2StaticCatalog.WeaponNames.TryGetValue(defIndex, out var name))
            return name;

        if (schema.Items.TryGetValue((int)defIndex, out var schemaName) && !string.IsNullOrWhiteSpace(schemaName))
            return schemaName;

        return CS2StaticCatalog.SpecialItems.GetValueOrDefault(defIndex);
    }

    private string ResolveDropIcon(CS2ItemsGameSchema schema, ContainerDropTemplate template)
    {
        var cached = ResolveIconHash(template.MarketHashName);
        if (!string.IsNullOrEmpty(cached))
            return cached;

        if (template.StickerKitId > 0)
            return GetStickerIconUrlCore(schema, template.StickerKitId) ?? string.Empty;

        if (template.KnifeDefIndex > 0)
            return TryResolveBaseItemIconFromIndex(schema, template.KnifeDefIndex, out var knifeIcon)
                ? knifeIcon
                : string.Empty;

        if (_iconIndex is not null
            && !string.IsNullOrEmpty(template.WeaponEntityName)
            && !string.IsNullOrEmpty(template.PaintInternalName)
            && _iconIndex.TryGetWeaponSkinIconUrl(template.WeaponEntityName, template.PaintInternalName, out var skinIcon))
        {
            return skinIcon;
        }

        return string.Empty;
    }

    private IReadOnlyList<PaintKitInfo> ComputePaintKitsForWeapon(uint defIndex)
    {
        var snapshot = _snapshot;
        return CS2LootGraphIndex.ComputePaintKitsForWeapon(
            snapshot.Schema.Value,
            snapshot.PaintIdsByInternalName.Value,
            defIndex);
    }

    private bool TryResolveSkinIconFromIndex(uint defIndex, int paintIndex, out string url)
    {
        url = string.Empty;
        if (_iconIndex is null)
            return false;

        return CS2StaticCatalog.WeaponEntityNames.TryGetValue(defIndex, out var entityName)
            && _snapshot.Schema.Value.PaintKitInternalNames.TryGetValue(paintIndex, out var paintInternal)
            && _iconIndex.TryGetWeaponSkinIconUrl(entityName, paintInternal, out url);
    }

    private bool TryResolveBaseItemIconFromIndex(uint defIndex, out string url)
        => TryResolveBaseItemIconFromIndex(_snapshot.Schema.Value, defIndex, out url);

    private bool TryResolveBaseItemIconFromIndex(CS2ItemsGameSchema schema, uint defIndex, out string url)
    {
        url = string.Empty;
        if (_iconIndex is null)
            return false;

        if (schema.ItemImagePaths.TryGetValue((int)defIndex, out var imagePath)
            && _iconIndex.TryGetIconUrl(imagePath, out url))
        {
            return true;
        }

        if (CS2StaticCatalog.WeaponEntityNames.TryGetValue(defIndex, out var entityName)
            && _iconIndex.TryGetIconUrl($"econ/weapons/base_weapons/{entityName}", out url))
        {
            return true;
        }

        return false;
    }

    private CS2ItemsGameSchema LoadSchema(ILogger<CS2ItemDefinitionProvider> logger)
    {
        var path = ResolveItemsGamePath();
        if (path is null)
        {
            logger.LogWarning("CS2 items_game.txt(.gz) was not found. Paint, sticker, and keychain names will use fallbacks.");
            return new CS2ItemsGameSchema();
        }

        _resolvedSchemaPath = path;
        logger.LogInformation("Loading CS2 schema from {Path}", path);

        return CS2ItemsGameSchema.Load(
            path,
            _assetCache ?? CS2SchemaAssetCache.Shared,
            localizationPath: null,
            allowBackgroundRefresh: true,
            locPath => ReloadWithLocalization(locPath, logger));
    }

    private static string? ResolveItemsGamePath()
    {
        var searchRoots = new[]
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory()
        };

        foreach (var root in searchRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var current = new DirectoryInfo(root);
            while (current is not null)
            {
                var compressedCandidate = Path.Combine(current.FullName, "dump", "cs2", "items_game.txt.gz");
                if (File.Exists(compressedCandidate))
                    return compressedCandidate;

                var candidate = Path.Combine(current.FullName, "dump", "cs2", "items_game.txt");
                if (File.Exists(candidate))
                    return candidate;

                current = current.Parent;
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsIconIndex)
            _iconIndex?.Dispose();

        if (_ownsAssetCache)
            _assetCache?.Dispose();
    }
}
