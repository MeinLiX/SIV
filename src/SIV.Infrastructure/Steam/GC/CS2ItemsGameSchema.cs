namespace SIV.Infrastructure.Steam.GC;

internal sealed record CaseItemInfo(string LocKey, string IconPath, int SupplyCrateSeries);
internal sealed record ItemSetEntry(string LocKey, List<string> SkinKeys);

/// <summary>
/// Parsed CS2 <c>items_game</c> schema model. Parsing, localization, and cached remote asset fetching
/// are delegated to <see cref="CS2SchemaParser"/>, <see cref="CS2LocalizationLoader"/>, and <see cref="CS2SchemaAssetCache"/>.
/// </summary>
internal sealed class CS2ItemsGameSchema
{
    public Dictionary<int, string> PaintKits { get; } = [];
    public Dictionary<int, string> StickerKits { get; } = [];
    public Dictionary<int, string> Keychains { get; } = [];
    public Dictionary<int, string> Items { get; } = [];
    public Dictionary<int, string> ItemImagePaths { get; } = [];
    public Dictionary<string, string> RarityColors { get; } = [];
    public Dictionary<int, string> QualityColors { get; } = [];

    public Dictionary<int, string> PaintKitInternalNames { get; } = [];
    public Dictionary<int, string> StickerKitInternalNames { get; } = [];
    public Dictionary<int, string> StickerKitMaterials { get; } = [];
    public Dictionary<int, string> KeychainImagePaths { get; } = [];
    public Dictionary<string, List<string>> ClientLootLists { get; } = [];
    public Dictionary<int, string> RevolvingLootLists { get; } = [];
    public Dictionary<int, CaseItemInfo> CaseItems { get; } = [];
    public Dictionary<string, ItemSetEntry> ItemSets { get; } = [];
    public Dictionary<int, string> GraffitiTints { get; } = [];
    public HashSet<int> NonMarketableDefIndices { get; } = [];

    internal Dictionary<int, string> PaintKitLocKeys { get; } = [];
    internal Dictionary<int, string> StickerKitLocKeys { get; } = [];
    internal Dictionary<int, string> KeychainLocKeys { get; } = [];
    internal Dictionary<int, string> ItemLocKeys { get; } = [];

    public static CS2ItemsGameSchema Load(string path, Action<string>? onLocalizationDownloaded = null)
        => Load(path, localizationPath: null, allowBackgroundRefresh: true, onLocalizationDownloaded);

    // Preserved internal signature for CS2ItemsGameSchemaTests reflection coverage.
    internal static CS2ItemsGameSchema Load(
        string path,
        string? localizationPath,
        bool allowBackgroundRefresh,
        Action<string>? onLocalizationDownloaded = null)
        => Load(path, CS2SchemaAssetCache.Shared, localizationPath, allowBackgroundRefresh, onLocalizationDownloaded);

    internal static CS2ItemsGameSchema Load(
        string path,
        CS2SchemaAssetCache assetCache,
        string? localizationPath = null,
        bool allowBackgroundRefresh = true,
        Action<string>? onLocalizationDownloaded = null)
    {
        var schema = new CS2ItemsGameSchema();
        CS2SchemaParser.ParseSinglePass(path, schema);

        var resolvedLocPath = localizationPath
            ?? assetCache.ResolveCachedLocalizationPath(allowBackgroundRefresh, onLocalizationDownloaded);
        if (resolvedLocPath is not null)
        {
            var localization = CS2LocalizationLoader.LoadLocalizationFromFile(resolvedLocPath);
            if (localization.Count > 0)
                CS2LocalizationLoader.ApplyAll(schema, localization);
        }

        // Release temporary localization lookup keys once applied so they don't stay pinned in RAM.
        schema.PaintKitLocKeys.Clear();
        schema.StickerKitLocKeys.Clear();
        schema.KeychainLocKeys.Clear();
        schema.ItemLocKeys.Clear();

        return schema;
    }

    // Preserved internal shims for reflection tests & legacy callers.
    internal static int TryParseQuotedTokens(ReadOnlySpan<char> line, out ReadOnlySpan<char> first, out ReadOnlySpan<char> second)
        => CS2SchemaParser.TryParseQuotedTokens(line, out first, out second);

    internal static Dictionary<string, string> LoadLocalizationFromFile(string locPath)
        => CS2LocalizationLoader.LoadLocalizationFromFile(locPath);

    internal static bool IsValidLocalizationFile(string path)
        => CS2LocalizationLoader.IsValidLocalizationFile(path);

    internal static uint GetCachedClientVersion(uint fallbackVersion, bool allowBackgroundRefresh = true)
        => CS2SchemaAssetCache.Shared.GetCachedClientVersion(fallbackVersion, allowBackgroundRefresh);

    internal static uint? TryReadClientVersion(string path)
        => CS2SchemaAssetCache.TryReadClientVersion(path);
}
