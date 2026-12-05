using System.IO.Compression;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Single-pass streaming Valve KeyValues (VDF) parser for CS2 <c>items_game.txt</c> / <c>items_game.txt.gz</c>.
/// Tracks anonymous block nesting depth cleanly so unexpected keyless braces cannot corrupt stack state.
/// </summary>
internal static class CS2SchemaParser
{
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

    public static void ParseSinglePass(string path, CS2ItemsGameSchema schema)
    {
        using var reader = OpenSchemaReader(path);
        ParseSinglePass(reader, schema);
    }

    internal static void ParseSinglePass(TextReader reader, CS2ItemsGameSchema schema)
    {
        var stack = new List<string>(8);
        string? pendingKey = null;
        var ignoredDepth = 0;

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
                    if (ignoredDepth > 0 || string.IsNullOrEmpty(pendingKey))
                    {
                        ignoredDepth++;
                        pendingKey = null;
                        continue;
                    }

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
                    continue;
                }

                if (trimmed[0] == '}')
                {
                    if (ignoredDepth > 0)
                    {
                        ignoredDepth--;
                        pendingKey = null;
                        continue;
                    }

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

            if (ignoredDepth > 0)
                continue;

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
                            schema.GraffitiTints.TryAdd(tintId, CS2LocalizationLoader.HumanizeTintName(stack[2]));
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
                                schema.Items[currentItemDefIndex] = CS2LocalizationLoader.HumanizeSchemaName(val);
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
                                schema.PaintKits[paintId] = CS2LocalizationLoader.SelectBetterName(schema.PaintKits.GetValueOrDefault(paintId), val);
                            }
                            else if (firstSpan.Equals("name", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.PaintKits.TryAdd(paintId, CS2LocalizationLoader.HumanizeSchemaName(val));
                                schema.PaintKitInternalNames.TryAdd(paintId, val);
                            }
                            else if (firstSpan.Equals("description_string", StringComparison.Ordinal))
                            {
                                schema.PaintKits.TryAdd(paintId, CS2LocalizationLoader.HumanizeSchemaName(secondSpan.ToString()));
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
                                schema.StickerKits[stickerId] = CS2LocalizationLoader.SelectBetterName(schema.StickerKits.GetValueOrDefault(stickerId), val);
                            }
                            else if (firstSpan.Equals("name", StringComparison.Ordinal))
                            {
                                var val = secondSpan.ToString();
                                schema.StickerKits.TryAdd(stickerId, CS2LocalizationLoader.HumanizeSchemaName(val));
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
                                schema.Keychains[keychainId] = CS2LocalizationLoader.SelectBetterName(schema.Keychains.GetValueOrDefault(keychainId), val);
                            }
                            else if (firstSpan.Equals("name", StringComparison.Ordinal))
                            {
                                schema.Keychains.TryAdd(keychainId, CS2LocalizationLoader.HumanizeSchemaName(secondSpan.ToString()));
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

    internal static StreamReader OpenSchemaReader(string path)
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
}
