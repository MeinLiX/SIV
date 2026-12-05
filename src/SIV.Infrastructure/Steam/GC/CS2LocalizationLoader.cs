namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Loads, validates (BOM/blank-line HTML-rejection scan), and applies CS2 English localization tokens
/// and fallback name humanizers onto <see cref="CS2ItemsGameSchema"/>.
/// </summary>
internal static class CS2LocalizationLoader
{
    public static bool IsValidLocalizationFile(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            using var reader = CS2SchemaParser.OpenSchemaReader(path);
            return IsValidLocalizationReader(reader);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValidLocalizationText(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return false;

        using var reader = new StringReader(content);
        return IsValidLocalizationReader(reader);
    }

    public static bool IsValidLocalizationStream(Stream stream)
    {
        if (stream is null)
            return false;

        using var reader = new StreamReader(stream, leaveOpen: true);
        return IsValidLocalizationReader(reader);
    }

    private static bool IsValidLocalizationReader(TextReader reader)
    {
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

    public static Dictionary<string, string> LoadLocalizationFromFile(string locPath)
    {
        using var reader = CS2SchemaParser.OpenSchemaReader(locPath);
        return LoadLocalizationFromReader(reader);
    }

    public static Dictionary<string, string> LoadLocalizationFromReader(TextReader reader)
    {
        var localization = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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

            var tokenCount = CS2SchemaParser.TryParseQuotedTokens(trimmed, out var firstSpan, out var secondSpan);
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

    public static void ApplyAll(CS2ItemsGameSchema schema, IReadOnlyDictionary<string, string> localization)
    {
        ApplyLocalization(schema, localization);
        ApplyOriginLocalization(schema, localization);
    }

    private static void ApplyLocalization(CS2ItemsGameSchema schema, IReadOnlyDictionary<string, string> localization)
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

    private static void ApplyOriginLocalization(CS2ItemsGameSchema schema, IReadOnlyDictionary<string, string> localization)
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

    internal static string SelectBetterName(string? existing, string candidate)
    {
        var normalized = HumanizeSchemaName(candidate);
        if (string.IsNullOrWhiteSpace(existing))
            return normalized;

        if (candidate.StartsWith('#') && !existing.Contains(' ', StringComparison.Ordinal))
            return normalized;

        return existing;
    }

    internal static string HumanizeTintName(string internalName)
    {
        var segments = internalName.Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
            segments[i] = char.ToUpperInvariant(segments[i][0]) + segments[i][1..].ToLowerInvariant();
        return string.Join(' ', segments);
    }

    internal static string HumanizeSchemaName(string value)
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
