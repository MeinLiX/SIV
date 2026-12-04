using System.IO.Compression;
using System.Net;

namespace SIV.Infrastructure.Steam.GC;

internal sealed record CaseItemInfo(string LocKey, string IconPath, int SupplyCrateSeries);
internal sealed record ItemSetEntry(string LocKey, List<string> SkinKeys);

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

    private Dictionary<int, string> PaintKitLocKeys { get; } = [];
    private Dictionary<int, string> StickerKitLocKeys { get; } = [];
    private Dictionary<int, string> KeychainLocKeys { get; } = [];
    private Dictionary<int, string> ItemLocKeys { get; } = [];

    private const string LocalizationFileName = "csgo_english.txt";
    private const string LocalizationUrl =
        "https://raw.githubusercontent.com/SteamDatabase/GameTracking-CS2/refs/heads/master/game/csgo/pak01_dir/resource/csgo_english.txt";
    private const string SteamInfFileName = "steam.inf";
    private const string SteamInfUrl =
        "https://raw.githubusercontent.com/SteamDatabase/GameTracking-CS2/refs/heads/master/game/csgo/steam.inf";
    private const long MaxLocalizationResponseBytes = 30L * 1024 * 1024;
    private const long MaxSteamInfResponseBytes = 16 * 1024;

    private static readonly TimeSpan LocalizationCacheMaxAge = TimeSpan.FromHours(24);
    private static readonly string CacheDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV", "cache");

    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static int _localizationRefreshInFlight;
    private static int _steamInfRefreshInFlight;

    private static readonly HashSet<string> KnownUntradablePrefabNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "collectible_untradable",
        "prestige_coin",
        "operation_coin",
        "quest_prefab",
        "hands",
        "campaign_prefab",
        "tournament_journal_prefab"
    };

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.All
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public static CS2ItemsGameSchema Load(string path, Action<string>? onLocalizationDownloaded = null)
        => Load(path, localizationPath: null, allowBackgroundRefresh: true, onLocalizationDownloaded);

    internal static CS2ItemsGameSchema Load(
        string path,
        string? localizationPath,
        bool allowBackgroundRefresh,
        Action<string>? onLocalizationDownloaded = null)
    {
        var schema = new CS2ItemsGameSchema();
        ParseSinglePass(path, schema);

        var resolvedLocPath = localizationPath ?? ResolveCachedLocalizationPath(allowBackgroundRefresh, onLocalizationDownloaded);
        if (resolvedLocPath is not null)
        {
            var localization = LoadLocalizationFromFile(resolvedLocPath);
            if (localization.Count > 0)
            {
                ApplyLocalization(schema, localization);
                ApplyOriginLocalization(schema, localization);
            }
        }

        return schema;
    }

    private static StreamReader OpenSchemaReader(string path)
    {
        if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            var fs = File.OpenRead(path);
            try
            {
                var gz = new GZipStream(fs, CompressionMode.Decompress);
                return new StreamReader(gz);
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }

        return File.OpenText(path);
    }

    private static void ParseSinglePass(string path, CS2ItemsGameSchema schema)
    {
        using var reader = OpenSchemaReader(path);

        var stack = new List<string>(8);
        string? pendingKey = null;

        // Quality block state (items_game -> qualities -> <name>)
        var currentQualityValue = -1;
        string? currentQualityHex = null;

        // Prefab inheritance & cannot-trade tracking (items_game -> prefabs -> <name>)
        var prefabParents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var untradablePrefabs = new HashSet<string>(KnownUntradablePrefabNames, StringComparer.OrdinalIgnoreCase);

        // Item block state (items_game -> items -> <defIndex>)
        var currentItemDefIndex = -1;
        string? currentItemLocKey = null;
        string? currentItemName = null;
        string? currentItemIcon = null;
        string? currentItemPrefab = null;
        var currentItemSeries = -1;
        var currentItemCannotTrade = false;
        var itemPrefabLinks = new List<(int DefIndex, string? Prefab, bool CannotTrade)>();

        // Item set block state (items_game -> item_sets -> <setName>)
        var currentSetName = string.Empty;
        string? currentSetLocKey = null;
        var currentSetItems = new List<string>();

        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.AsSpan().Trim();
            if (trimmed.IsEmpty || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (trimmed.Length == 1)
            {
                if (trimmed[0] == '{')
                {
                    if (!string.IsNullOrEmpty(pendingKey))
                    {
                        stack.Add(pendingKey);
                        if (stack.Count == 3 && stack[0] == "items_game")
                        {
                            if (stack[1] == "items" && int.TryParse(pendingKey, out var di))
                            {
                                currentItemDefIndex = di;
                                currentItemLocKey = null;
                                currentItemName = null;
                                currentItemIcon = null;
                                currentItemPrefab = null;
                                currentItemSeries = -1;
                                currentItemCannotTrade = false;
                            }
                            else if (stack[1] == "item_sets")
                            {
                                currentSetName = pendingKey;
                                currentSetLocKey = null;
                                currentSetItems.Clear();
                            }
                            else if (stack[1] == "qualities")
                            {
                                currentQualityValue = -1;
                                currentQualityHex = null;
                            }
                        }
                        pendingKey = null;
                    }
                    continue;
                }

                if (trimmed[0] == '}')
                {
                    if (stack.Count == 3 && stack[0] == "items_game")
                    {
                        var section = stack[1];
                        if (section == "qualities")
                        {
                            if (currentQualityValue >= 0 && currentQualityHex is not null)
                                schema.QualityColors[currentQualityValue] = currentQualityHex;

                            currentQualityValue = -1;
                            currentQualityHex = null;
                        }
                        else if (section == "items" && currentItemDefIndex >= 0)
                        {
                            if (currentItemSeries >= 0 &&
                                (currentItemPrefab is "weapon_case" or "weapon_case_base" or "weapon_case_souvenirpkg"
                                    or "weapon_case_selfopening_collection"
                                    || currentItemName?.StartsWith("crate_", StringComparison.Ordinal) == true))
                            {
                                var locKey = currentItemLocKey ?? currentItemName ?? $"Case #{currentItemDefIndex}";
                                var icon = currentItemIcon ?? "econ/weapon_cases/weapon_case_generic";
                                schema.CaseItems.TryAdd(currentItemDefIndex, new CaseItemInfo(locKey, icon, currentItemSeries));
                            }

                            if (currentItemCannotTrade || !string.IsNullOrEmpty(currentItemPrefab))
                                itemPrefabLinks.Add((currentItemDefIndex, currentItemPrefab, currentItemCannotTrade));

                            currentItemDefIndex = -1;
                            currentItemLocKey = null;
                            currentItemName = null;
                            currentItemIcon = null;
                            currentItemPrefab = null;
                            currentItemSeries = -1;
                            currentItemCannotTrade = false;
                        }
                        else if (section == "item_sets" && !string.IsNullOrEmpty(currentSetName))
                        {
                            if (currentSetLocKey is not null || currentSetItems.Count > 0)
                            {
                                schema.ItemSets.TryAdd(currentSetName, new ItemSetEntry(
                                    currentSetLocKey ?? currentSetName,
                                    [.. currentSetItems]));
                            }
                            currentSetName = string.Empty;
                            currentSetLocKey = null;
                            currentSetItems.Clear();
                        }
                    }

                    pendingKey = null;
                    if (stack.Count > 0)
                        stack.RemoveAt(stack.Count - 1);
                    continue;
                }
            }

            var tokenCount = TryParseQuotedTokens(trimmed, out var firstSpan, out var secondSpan);
            if (tokenCount == 1)
            {
                pendingKey = firstSpan.ToString();
                continue;
            }

            if (tokenCount < 2 || stack.Count < 2 || !string.Equals(stack[0], "items_game", StringComparison.Ordinal))
                continue;

            var topSection = stack[1];

            if (stack.Count == 2)
            {
                if (topSection == "revolving_loot_lists" && int.TryParse(firstSpan, out var series))
                    schema.RevolvingLootLists.TryAdd(series, secondSpan.ToString());

                continue;
            }

            if (stack.Count == 3)
            {
                switch (topSection)
                {
                    case "qualities":
                        if (firstSpan.Equals("value", StringComparison.Ordinal) && int.TryParse(secondSpan, out var qv))
                            currentQualityValue = qv;
                        else if (firstSpan.Equals("hexColor", StringComparison.Ordinal))
                            currentQualityHex = secondSpan.ToString();
                        break;

                    case "colors":
                        if (firstSpan.Equals("hex_color", StringComparison.Ordinal))
                            schema.RarityColors[stack[2]] = secondSpan.ToString();
                        break;

                    case "graffiti_tints":
                        if (firstSpan.Equals("id", StringComparison.Ordinal) && int.TryParse(secondSpan, out var tintId))
                            schema.GraffitiTints.TryAdd(tintId, HumanizeTintName(stack[2]));
                        break;

                    case "prefabs":
                        if (firstSpan.Equals("prefab", StringComparison.Ordinal))
                            prefabParents[stack[2]] = secondSpan.ToString();
                        break;

                    case "items":
                        if (currentItemDefIndex >= 0)
                        {
                            if (firstSpan.Equals("item_name", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.ItemLocKeys[currentItemDefIndex] = val;
                                schema.Items[currentItemDefIndex] = HumanizeSchemaName(val);
                                currentItemLocKey = val;
                            }
                            else if (firstSpan.Equals("image_inventory", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.ItemImagePaths[currentItemDefIndex] = val;
                                currentItemIcon = val;
                            }
                            else if (firstSpan.Equals("name", StringComparison.Ordinal))
                            {
                                currentItemName = secondSpan.ToString();
                            }
                            else if (firstSpan.Equals("prefab", StringComparison.Ordinal))
                            {
                                currentItemPrefab = secondSpan.ToString();
                            }
                        }
                        break;

                    case "paint_kits":
                        if (int.TryParse(stack[2], out var paintId))
                        {
                            if (firstSpan.Equals("description_tag", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.PaintKitLocKeys[paintId] = val.TrimStart('#');
                                schema.PaintKits[paintId] = SelectBetterName(schema.PaintKits.GetValueOrDefault(paintId), val);
                            }
                            else if (firstSpan.Equals("name", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.PaintKits.TryAdd(paintId, HumanizeSchemaName(val));
                                schema.PaintKitInternalNames.TryAdd(paintId, val);
                            }
                            else if (firstSpan.Equals("description_string", StringComparison.Ordinal))
                            {
                                schema.PaintKits.TryAdd(paintId, HumanizeSchemaName(secondSpan.ToString()));
                            }
                        }
                        break;

                    case "sticker_kits":
                        if (int.TryParse(stack[2], out var stickerId))
                        {
                            if (firstSpan.Equals("item_name", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.StickerKitLocKeys[stickerId] = val.TrimStart('#');
                                schema.StickerKits[stickerId] = SelectBetterName(schema.StickerKits.GetValueOrDefault(stickerId), val);
                            }
                            else if (firstSpan.Equals("name", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.StickerKits.TryAdd(stickerId, HumanizeSchemaName(val));
                                schema.StickerKitInternalNames.TryAdd(stickerId, val);
                            }
                            else if (firstSpan.Equals("sticker_material", StringComparison.Ordinal))
                            {
                                schema.StickerKitMaterials.TryAdd(stickerId, secondSpan.ToString());
                            }
                        }
                        break;

                    case "keychain_definitions":
                        if (int.TryParse(stack[2], out var keychainId))
                        {
                            if (firstSpan.Equals("loc_name", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.KeychainLocKeys[keychainId] = val.TrimStart('#');
                                schema.Keychains[keychainId] = SelectBetterName(schema.Keychains.GetValueOrDefault(keychainId), val);
                            }
                            else if (firstSpan.Equals("name", StringComparison.Ordinal))
                            {
                                schema.Keychains.TryAdd(keychainId, HumanizeSchemaName(secondSpan.ToString()));
                            }
                            else if (firstSpan.Equals("image_inventory", StringComparison.Ordinal))
                            {
                                schema.KeychainImagePaths.TryAdd(keychainId, secondSpan.ToString());
                            }
                        }
                        break;

                    case "client_loot_lists":
                        var listName = stack[2];
                        if (!schema.ClientLootLists.TryGetValue(listName, out var entries))
                        {
                            entries = [];
                            schema.ClientLootLists[listName] = entries;
                        }
                        entries.Add(firstSpan.ToString());
                        break;

                    case "item_sets":
                        if (!string.IsNullOrEmpty(currentSetName) && firstSpan.Equals("name", StringComparison.Ordinal))
                            currentSetLocKey = secondSpan.ToString();
                        break;
                }

                continue;
            }

            // stack.Count >= 4
            if (topSection == "items" && currentItemDefIndex >= 0)
            {
                if (firstSpan.Equals("value", StringComparison.Ordinal)
                    && stack[^1] == "set supply crate series"
                    && int.TryParse(secondSpan, out var sv))
                {
                    currentItemSeries = sv;
                }
                else if (stack.Count == 4
                    && stack[3] == "attributes"
                    && firstSpan.Equals("cannot trade", StringComparison.Ordinal)
                    && secondSpan.Equals("1", StringComparison.Ordinal))
                {
                    currentItemCannotTrade = true;
                }
            }
            else if (topSection == "prefabs"
                && stack.Count == 4
                && stack[3] == "attributes"
                && firstSpan.Equals("cannot trade", StringComparison.Ordinal)
                && secondSpan.Equals("1", StringComparison.Ordinal))
            {
                untradablePrefabs.Add(stack[2]);
            }
            else if (topSection == "item_sets" && stack.Count == 4 && stack[3] == "items")
            {
                currentSetItems.Add(firstSpan.ToString());
            }
        }

        ResolveNonMarketableItems(schema, prefabParents, untradablePrefabs, itemPrefabLinks);
    }

    private static void ResolveNonMarketableItems(
        CS2ItemsGameSchema schema,
        Dictionary<string, string> prefabParents,
        HashSet<string> untradablePrefabs,
        List<(int DefIndex, string? Prefab, bool CannotTrade)> itemPrefabLinks)
    {
        var prefabCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        bool IsPrefabUntradable(string prefabSpec, int depth = 0)
        {
            if (depth > 8 || string.IsNullOrWhiteSpace(prefabSpec))
                return false;

            if (prefabCache.TryGetValue(prefabSpec, out var cached))
                return cached;

            var result = false;
            foreach (var token in prefabSpec.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (untradablePrefabs.Contains(token))
                {
                    result = true;
                    break;
                }

                if (prefabParents.TryGetValue(token, out var parentSpec) && IsPrefabUntradable(parentSpec, depth + 1))
                {
                    result = true;
                    break;
                }
            }

            prefabCache[prefabSpec] = result;
            return result;
        }

        foreach (var (defIndex, prefab, cannotTrade) in itemPrefabLinks)
        {
            if (cannotTrade || (prefab is not null && IsPrefabUntradable(prefab)))
                schema.NonMarketableDefIndices.Add(defIndex);
        }
    }

    internal static int TryParseQuotedTokens(ReadOnlySpan<char> line, out ReadOnlySpan<char> first, out ReadOnlySpan<char> second)
    {
        first = default;
        second = default;

        var pos = 0;
        if (!TryReadNextQuotedToken(line, ref pos, out first))
            return 0;

        if (!TryReadNextQuotedToken(line, ref pos, out second))
            return 1;

        return 2;
    }

    private static bool TryReadNextQuotedToken(ReadOnlySpan<char> line, scoped ref int pos, out ReadOnlySpan<char> token)
    {
        token = default;

        while (pos < line.Length)
        {
            var c = line[pos];
            if (c == '/' && pos + 1 < line.Length && line[pos + 1] == '/')
                return false;

            if (c == '"')
            {
                var start = ++pos;
                while (pos < line.Length)
                {
                    if (line[pos] == '\\' && pos + 1 < line.Length && line[pos + 1] == '"')
                    {
                        pos += 2;
                        continue;
                    }

                    if (line[pos] == '"')
                    {
                        token = line[start..pos];
                        pos++;
                        return true;
                    }

                    pos++;
                }

                return false;
            }

            pos++;
        }

        return false;
    }

    private static void ApplyOriginLocalization(CS2ItemsGameSchema schema, Dictionary<string, string> localization)
    {
        foreach (var defIndex in schema.CaseItems.Keys.ToList())
        {
            var caseInfo = schema.CaseItems[defIndex];
            var locKey = caseInfo.LocKey.TrimStart('#');
            if (localization.TryGetValue(locKey, out var name) && !string.IsNullOrWhiteSpace(name))
                schema.CaseItems[defIndex] = caseInfo with { LocKey = name };
        }

        foreach (var setName in schema.ItemSets.Keys.ToList())
        {
            var setEntry = schema.ItemSets[setName];
            var locKey = setEntry.LocKey.TrimStart('#');
            if (localization.TryGetValue(locKey, out var name) && !string.IsNullOrWhiteSpace(name))
                schema.ItemSets[setName] = setEntry with { LocKey = name };
        }
    }

    internal static Dictionary<string, string> LoadLocalizationFromFile(string locPath)
    {
        var localization = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using var reader = File.OpenText(locPath);
        var inTokens = false;

        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.AsSpan().Trim();
            if (trimmed.IsEmpty || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (trimmed.Length == 1)
            {
                if (trimmed[0] == '}' && inTokens)
                    inTokens = false;
                continue;
            }

            var tokenCount = TryParseQuotedTokens(trimmed, out var firstSpan, out var secondSpan);
            if (tokenCount == 1)
            {
                if (firstSpan.Equals("Tokens", StringComparison.OrdinalIgnoreCase))
                    inTokens = true;
                continue;
            }

            if (tokenCount >= 2 && inTokens)
            {
                localization[firstSpan.ToString()] = secondSpan.ToString();
            }
        }

        return localization;
    }

    private static void ApplyLocalization(CS2ItemsGameSchema schema, Dictionary<string, string> localization)
    {
        foreach (var (id, locKey) in schema.PaintKitLocKeys)
        {
            if (localization.TryGetValue(locKey, out var name) && !string.IsNullOrWhiteSpace(name))
                schema.PaintKits[id] = name;
        }

        foreach (var (id, locKey) in schema.StickerKitLocKeys)
        {
            if (localization.TryGetValue(locKey, out var name) && !string.IsNullOrWhiteSpace(name))
                schema.StickerKits[id] = name;
        }

        foreach (var (id, locKey) in schema.KeychainLocKeys)
        {
            if (localization.TryGetValue(locKey, out var name) && !string.IsNullOrWhiteSpace(name))
                schema.Keychains[id] = name;
        }

        foreach (var (id, locKey) in schema.ItemLocKeys)
        {
            var key = locKey.TrimStart('#');
            if (localization.TryGetValue(key, out var name) && !string.IsNullOrWhiteSpace(name))
                schema.Items[id] = name;
        }

        foreach (var tintId in schema.GraffitiTints.Keys.ToList())
        {
            var locKey = $"Attrib_SprayTintValue_{tintId}";
            if (localization.TryGetValue(locKey, out var name) && !string.IsNullOrWhiteSpace(name))
                schema.GraffitiTints[tintId] = name;
        }
    }

    private static string? ResolveCachedLocalizationPath(bool allowBackgroundRefresh, Action<string>? onLocalizationDownloaded)
    {
        var cachedPath = Path.Combine(CacheDir, LocalizationFileName);
        var hasValidCache = IsValidLocalizationFile(cachedPath);

        if (hasValidCache)
        {
            if (allowBackgroundRefresh && (DateTime.UtcNow - File.GetLastWriteTimeUtc(cachedPath)) >= LocalizationCacheMaxAge)
                TriggerBackgroundLocalizationRefresh(cachedPath, onLocalizationDownloaded);

            return cachedPath;
        }

        if (allowBackgroundRefresh)
            TriggerBackgroundLocalizationRefresh(cachedPath, onLocalizationDownloaded);

        return null;
    }

    internal static uint GetCachedClientVersion(uint fallbackVersion, bool allowBackgroundRefresh = true)
    {
        var cachedPath = Path.Combine(CacheDir, SteamInfFileName);
        uint? parsed = TryReadClientVersion(cachedPath);

        if (allowBackgroundRefresh)
        {
            var needsRefresh = parsed is null
                || !File.Exists(cachedPath)
                || (DateTime.UtcNow - File.GetLastWriteTimeUtc(cachedPath)) >= LocalizationCacheMaxAge;
            if (needsRefresh)
                TriggerBackgroundSteamInfRefresh(cachedPath);
        }

        return parsed ?? fallbackVersion;
    }

    internal static uint? TryReadClientVersion(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            foreach (var line in File.ReadLines(path))
            {
                var span = line.AsSpan().Trim();
                if (span.StartsWith("ClientVersion=", StringComparison.OrdinalIgnoreCase))
                {
                    var valueSpan = span["ClientVersion=".Length..].Trim();
                    if (uint.TryParse(valueSpan, out var version) && version > 0)
                        return version;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static void TriggerBackgroundSteamInfRefresh(string cachedPath)
    {
        if (Interlocked.CompareExchange(ref _steamInfRefreshInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                using var response = await SharedHttp.GetAsync(SteamInfUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return;

                var data = await BoundedHttpReader.ReadStringAsync(response.Content, MaxSteamInfResponseBytes).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(data)
                    || !data.Contains("ClientVersion=", StringComparison.OrdinalIgnoreCase))
                    return;

                var tempPath = $"{cachedPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllTextAsync(tempPath, data).ConfigureAwait(false);
                    File.Move(tempPath, cachedPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _steamInfRefreshInFlight, 0);
            }
        });
    }

    internal static bool IsValidLocalizationFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;

            using var reader = File.OpenText(path);
            for (var i = 0; i < 16; i++)
            {
                var line = reader.ReadLine();
                if (line is null)
                    return false;

                var trimmed = line.AsSpan().TrimStart("\uFEFF \t");
                if (trimmed.IsEmpty)
                    continue;

                return !trimmed.StartsWith("<", StringComparison.Ordinal);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void TriggerBackgroundLocalizationRefresh(string cachedPath, Action<string>? onLocalizationDownloaded)
    {
        if (Interlocked.CompareExchange(ref _localizationRefreshInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var updated = await RefreshLocalizationCacheAsync(cachedPath, CancellationToken.None).ConfigureAwait(false);
                if (updated && onLocalizationDownloaded is not null)
                    onLocalizationDownloaded(cachedPath);
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _localizationRefreshInFlight, 0);
            }
        });
    }

    private static async Task<bool> RefreshLocalizationCacheAsync(string cachedPath, CancellationToken ct)
    {
        Directory.CreateDirectory(CacheDir);
        var data = await BoundedHttpReader.GetStringBoundedAsync(SharedHttp, LocalizationUrl, MaxLocalizationResponseBytes, ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(data) || data.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
            return false;

        var tempPath = $"{cachedPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, data, ct).ConfigureAwait(false);
            File.Move(tempPath, cachedPath, overwrite: true);
            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
            }
            return false;
        }
    }

    private static string SelectBetterName(string? existing, string candidate)
    {
        var normalized = HumanizeSchemaName(candidate);
        if (string.IsNullOrWhiteSpace(existing))
            return normalized;

        if (candidate.StartsWith('#') && !existing.Contains(' ', StringComparison.Ordinal))
            return normalized;

        return existing;
    }

    private static string HumanizeTintName(string internalName)
    {
        var segments = internalName.Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
            segments[i] = char.ToUpperInvariant(segments[i][0]) + segments[i][1..].ToLowerInvariant();
        return string.Join(' ', segments);
    }

    private static string HumanizeSchemaName(string value)
    {
        var normalized = value.Trim().TrimStart('#');
        normalized = normalized
            .Replace("PaintKit_", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("StickerKit_", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("keychain_", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("_Tag", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("_desc", string.Empty, StringComparison.OrdinalIgnoreCase);

        var segments = normalized.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 1 && segments[0].Length <= 3 && segments[0].All(char.IsLetter))
        {
            segments = segments[1..];
        }

        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = HumanizeWord(segments[i]);
        }

        return string.Join(' ', segments);
    }

    private static string HumanizeWord(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "ak47" => "AK-47",
            "m4a1s" => "M4A1-S",
            "m4a4" => "M4A4",
            "m4a1" => "M4A4",
            "sg553" => "SG 553",
            "g3sg1" => "G3SG1",
            "ssg08" => "SSG 08",
            "cz75a" => "CZ75-Auto",
            "mp5sd" => "MP5-SD",
            "p250" => "P250",
            "p2000" => "P2000",
            "usp" => "USP",
            "usps" => "USP-S",
            "xm1014" => "XM1014",
            "awp" => "AWP",
            "aug" => "AUG",
            "nova" => "Nova",
            "bizon" => "PP-Bizon",
            "mac10" => "MAC-10",
            "ump45" => "UMP-45",
            "mp7" => "MP7",
            "mp9" => "MP9",
            "tec9" => "Tec-9",
            "fiveseven" => "Five-SeveN",
            "deagle" => "Desert Eagle",
            "hkp2000" => "P2000",
            "galilar" => "Galil AR",
            "famas" => "FAMAS",
            "glock18" => "Glock-18",
            "dualberretta" => "Dual Berettas",
            "elite" => "Dual Berettas",
            _ => char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant()
        };
    }
}
