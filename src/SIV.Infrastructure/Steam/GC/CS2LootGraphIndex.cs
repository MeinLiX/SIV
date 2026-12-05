using SIV.Domain.Entities;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Immutable container drop template storing identity keys so icon resolution can always query
/// both the market hash cache and late-loaded <see cref="CS2IconIndex"/> without mutating shared instances.
/// </summary>
internal sealed record ContainerDropTemplate(
    string Name,
    string Subtitle,
    string MarketHashName,
    string? WeaponEntityName,
    string? PaintInternalName,
    int StickerKitId,
    uint KnifeDefIndex);

/// <summary>
/// Builds CS2 loot-list origin graphs, immutable container drop templates, and per-weapon paint kit lists.
/// </summary>
internal static class CS2LootGraphIndex
{
    public static Dictionary<string, int> BuildPaintIdsByInternalName(CS2ItemsGameSchema schema)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, internalName) in schema.PaintKitInternalNames)
            map.TryAdd(internalName, id);
        return map;
    }

    public static Dictionary<string, List<ItemOriginInfo>> BuildOriginMap(CS2ItemsGameSchema schema)
    {
        var map = new Dictionary<string, List<ItemOriginInfo>>(StringComparer.OrdinalIgnoreCase);

        var seriesToCase = new Dictionary<int, (CaseItemInfo Info, int DefIndex)>();
        foreach (var (defIdx, caseInfo) in schema.CaseItems)
            seriesToCase.TryAdd(caseInfo.SupplyCrateSeries, (caseInfo, defIdx));

        var lootListToSeries = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (series, listName) in schema.RevolvingLootLists)
        {
            if (!lootListToSeries.TryGetValue(listName, out var seriesList))
            {
                seriesList = [];
                lootListToSeries[listName] = seriesList;
            }
            seriesList.Add(series);
        }

        var childToParents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (listName, entries) in schema.ClientLootLists)
        {
            foreach (var entry in entries)
            {
                if (entry.StartsWith('['))
                    continue;

                if (!childToParents.TryGetValue(entry, out var parents))
                {
                    parents = [];
                    childToParents[entry] = parents;
                }
                parents.Add(listName);
            }
        }

        HashSet<int> ResolveToSeries(string listName, HashSet<string>? visited = null)
        {
            visited ??= [];
            var result = new HashSet<int>();

            if (!visited.Add(listName))
                return result;

            if (lootListToSeries.TryGetValue(listName, out var directSeries))
            {
                foreach (var s in directSeries)
                    result.Add(s);
            }

            if (childToParents.TryGetValue(listName, out var parents))
            {
                foreach (var parent in parents)
                {
                    foreach (var s in ResolveToSeries(parent, visited))
                        result.Add(s);
                }
            }

            return result;
        }

        foreach (var (listName, entries) in schema.ClientLootLists)
        {
            foreach (var entry in entries)
            {
                if (!entry.StartsWith('['))
                    continue;

                var seriesSet = ResolveToSeries(listName);
                foreach (var series in seriesSet)
                {
                    if (!seriesToCase.TryGetValue(series, out var caseEntry))
                        continue;

                    if (!map.TryGetValue(entry, out var origins))
                    {
                        origins = [];
                        map[entry] = origins;
                    }

                    if (!origins.Any(o => o.Name == caseEntry.Info.LocKey && o.Type == ItemOriginType.Case))
                        origins.Add(new ItemOriginInfo { Name = caseEntry.Info.LocKey, DefIndex = caseEntry.DefIndex, Type = ItemOriginType.Case });
                }
            }
        }

        foreach (var (_, setEntry) in schema.ItemSets)
        {
            foreach (var skinKey in setEntry.SkinKeys)
            {
                if (!map.TryGetValue(skinKey, out var origins))
                {
                    origins = [];
                    map[skinKey] = origins;
                }

                if (!origins.Any(o => o.Name == setEntry.LocKey && o.Type == ItemOriginType.Collection))
                    origins.Add(new ItemOriginInfo { Name = setEntry.LocKey, Type = ItemOriginType.Collection });
            }
        }

        return map;
    }

    public static Dictionary<int, IReadOnlyList<ContainerDropTemplate>> BuildContainerDropMap(
        CS2ItemsGameSchema schema,
        IReadOnlyDictionary<string, int> paintIdsByInternalName,
        Func<uint, string?> getItemName)
    {
        var map = new Dictionary<int, IReadOnlyList<ContainerDropTemplate>>();
        var stickerIdsByInternalName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (stickerId, internalName) in schema.StickerKitInternalNames)
            stickerIdsByInternalName.TryAdd(internalName, stickerId);
        var defIndexByEntityName = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entityDefIndex, entityName) in CS2StaticCatalog.WeaponEntityNames)
            defIndexByEntityName.TryAdd(entityName, entityDefIndex);

        foreach (var (defIndex, containerInfo) in schema.CaseItems)
        {
            if (!schema.RevolvingLootLists.TryGetValue(containerInfo.SupplyCrateSeries, out var topList))
                continue;

            var seenLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDrops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var drops = new List<ContainerDropTemplate>();

            VisitLootList(topList);

            if (drops.Count > 0)
                map[defIndex] = drops;

            void VisitLootList(string listName)
            {
                if (!seenLists.Add(listName))
                    return;

                if (!schema.ClientLootLists.TryGetValue(listName, out var entries))
                {
                    if (IsUnusualLootList(listName))
                        AddKnifeDrops();
                    return;
                }

                foreach (var entry in entries)
                {
                    if (TryCreateDropTemplate(entry, schema, paintIdsByInternalName, stickerIdsByInternalName, defIndexByEntityName, getItemName, out var drop))
                    {
                        if (seenDrops.Add(drop.Name))
                            drops.Add(drop);
                        continue;
                    }

                    if (IsUnusualLootList(entry))
                    {
                        AddKnifeDrops();
                        continue;
                    }

                    VisitLootList(entry);
                }
            }

            void AddKnifeDrops()
            {
                foreach (var knifeDefIndex in CS2StaticCatalog.WeaponNames.Keys.Where(static k => k >= 500).OrderBy(static k => k))
                {
                    var name = getItemName(knifeDefIndex);
                    if (string.IsNullOrWhiteSpace(name) || !seenDrops.Add(name))
                        continue;

                    drops.Add(new ContainerDropTemplate(
                        Name: name,
                        Subtitle: "Vanilla",
                        MarketHashName: $"★ {name}",
                        WeaponEntityName: null,
                        PaintInternalName: null,
                        StickerKitId: 0,
                        KnifeDefIndex: knifeDefIndex));
                }
            }
        }

        return map;
    }

    public static IReadOnlyList<PaintKitInfo> ComputePaintKitsForWeapon(
        CS2ItemsGameSchema schema,
        IReadOnlyDictionary<string, int> paintIdsByInternalName,
        uint defIndex)
    {
        if (!CS2StaticCatalog.WeaponEntityNames.TryGetValue(defIndex, out var entityName))
            return [];

        var result = new List<PaintKitInfo>();
        var seenPaintIds = new HashSet<int>();

        if (CS2StaticCatalog.IsKnife(defIndex) && CS2StaticCatalog.KnifePaintKitsByDef.TryGetValue(defIndex, out var knifePaintKits))
        {
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var paintId in knifePaintKits)
            {
                if (schema.PaintKits.TryGetValue(paintId, out var name)
                    && !string.IsNullOrWhiteSpace(name)
                    && seenNames.Add(name))
                {
                    result.Add(new PaintKitInfo(paintId, name));
                }
            }

            return result.OrderBy(static p => p.Name).ToList();
        }

        void CollectFromEntries(IEnumerable<string> entries)
        {
            foreach (var entry in entries)
            {
                if (!entry.StartsWith('['))
                    continue;

                var sep = entry.IndexOf(']');
                if (sep <= 1 || sep >= entry.Length - 1)
                    continue;

                var internalName = entry[1..sep];
                var entryEntityName = entry[(sep + 1)..];

                if (!string.Equals(entryEntityName, entityName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!paintIdsByInternalName.TryGetValue(internalName, out var paintId))
                    continue;

                if (!seenPaintIds.Add(paintId))
                    continue;

                if (schema.PaintKits.TryGetValue(paintId, out var paintName) && !string.IsNullOrWhiteSpace(paintName))
                    result.Add(new PaintKitInfo(paintId, paintName));
            }
        }

        foreach (var (_, entries) in schema.ClientLootLists)
            CollectFromEntries(entries);

        foreach (var (_, setEntry) in schema.ItemSets)
            CollectFromEntries(setEntry.SkinKeys);

        return result.OrderBy(static p => p.Name).ToList();
    }

    private static bool TryCreateDropTemplate(
        string lootEntry,
        CS2ItemsGameSchema schema,
        IReadOnlyDictionary<string, int> paintIdsByInternalName,
        IReadOnlyDictionary<string, int> stickerIdsByInternalName,
        IReadOnlyDictionary<string, uint> defIndexByEntityName,
        Func<uint, string?> getItemName,
        out ContainerDropTemplate drop)
    {
        drop = null!;

        if (!lootEntry.StartsWith("[", StringComparison.Ordinal))
            return false;

        var separatorIndex = lootEntry.IndexOf(']');
        if (separatorIndex <= 1 || separatorIndex >= lootEntry.Length - 1)
            return false;

        var internalName = lootEntry[1..separatorIndex];
        var entityName = lootEntry[(separatorIndex + 1)..];

        if (string.Equals(entityName, "sticker", StringComparison.OrdinalIgnoreCase))
        {
            if (!stickerIdsByInternalName.TryGetValue(internalName, out var stickerId))
                return false;

            if (!schema.StickerKits.TryGetValue(stickerId, out var name) || string.IsNullOrWhiteSpace(name))
                return false;

            drop = new ContainerDropTemplate(
                Name: name,
                Subtitle: "Sticker",
                MarketHashName: $"Sticker | {name}",
                WeaponEntityName: null,
                PaintInternalName: null,
                StickerKitId: stickerId,
                KnifeDefIndex: 0);
            return true;
        }

        if (!defIndexByEntityName.TryGetValue(entityName, out var defIndex))
            return false;

        var baseName = getItemName(defIndex);
        if (string.IsNullOrWhiteSpace(baseName))
            return false;

        if (CS2StaticCatalog.IsKnife(defIndex))
        {
            drop = new ContainerDropTemplate(
                Name: baseName,
                Subtitle: "Vanilla",
                MarketHashName: $"★ {baseName}",
                WeaponEntityName: null,
                PaintInternalName: null,
                StickerKitId: 0,
                KnifeDefIndex: defIndex);
            return true;
        }

        var hasPaint = paintIdsByInternalName.TryGetValue(internalName, out var paintId);
        var paintName = hasPaint && schema.PaintKits.TryGetValue(paintId, out var pn) ? pn : null;

        var dropName = string.IsNullOrWhiteSpace(paintName) ? baseName : $"{baseName} | {paintName}";

        drop = new ContainerDropTemplate(
            Name: dropName,
            Subtitle: string.Empty,
            MarketHashName: dropName,
            WeaponEntityName: entityName,
            PaintInternalName: internalName,
            StickerKitId: 0,
            KnifeDefIndex: 0);
        return true;
    }

    private static bool IsUnusualLootList(string listName)
        => listName.EndsWith("_unusual", StringComparison.OrdinalIgnoreCase);
}
