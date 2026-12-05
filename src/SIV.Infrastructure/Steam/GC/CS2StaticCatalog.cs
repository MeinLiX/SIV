namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Static CS2 weapon, entity, rarity/quality fallback color, and knife paint-kit lookup tables.
/// </summary>
internal static class CS2StaticCatalog
{
    public static readonly Dictionary<int, string> RarityColorKeys = new()
    {
        [0] = "desc_default",     // Default
        [1] = "desc_common",      // Consumer Grade
        [2] = "desc_uncommon",    // Industrial Grade
        [3] = "desc_rare",        // Mil-Spec
        [4] = "desc_mythical",    // Restricted
        [5] = "desc_legendary",   // Classified
        [6] = "desc_ancient",     // Covert
        [7] = "desc_immortal",    // Contraband
        [99] = "desc_unusual",    // Special (★)
    };

    public static readonly Dictionary<string, string> FallbackRarityColors = new()
    {
        ["desc_default"] = "#ded6cc",
        ["desc_common"] = "#b0c3d9",
        ["desc_uncommon"] = "#5e98d9",
        ["desc_rare"] = "#4b69ff",
        ["desc_mythical"] = "#8847ff",
        ["desc_legendary"] = "#d32ce6",
        ["desc_ancient"] = "#eb4b4b",
        ["desc_immortal"] = "#e4ae39",
        ["desc_unusual"] = "#ffd700",
        ["desc_strange"] = "#CF6A32",
    };

    public static readonly Dictionary<int, string> FallbackQualityColors = new()
    {
        [0] = "#B2B2B2",   // normal
        [1] = "#4D7455",   // genuine
        [2] = "#476291",   // vintage
        [3] = "#8650AC",   // unusual
        [4] = "#D2D2D2",   // unique
        [5] = "#70B04A",   // community
        [6] = "#A50F79",   // developer
        [7] = "#70B04A",   // selfmade
        [8] = "#FFEEEE",   // customized
        [9] = "#CF6A32",   // strange
        [10] = "#8650AC",  // completed
        [11] = "#8650AC",  // haunted
        [12] = "#FFD700",  // tournament
        [13] = "#FFD7AA",  // highlight
        [14] = "#B43232",  // volatile
    };

    public static readonly Dictionary<uint, string> WeaponNames = new()
    {
        [1] = "Desert Eagle",
        [2] = "Dual Berettas",
        [3] = "Five-SeveN",
        [4] = "Glock-18",
        [7] = "AK-47",
        [8] = "AUG",
        [9] = "AWP",
        [10] = "FAMAS",
        [11] = "G3SG1",
        [13] = "Galil AR",
        [14] = "M249",
        [16] = "M4A4",
        [17] = "MAC-10",
        [19] = "P90",
        [23] = "MP5-SD",
        [24] = "UMP-45",
        [25] = "XM1014",
        [26] = "PP-Bizon",
        [27] = "MAG-7",
        [28] = "Negev",
        [29] = "Sawed-Off",
        [30] = "Tec-9",
        [31] = "Zeus x27",
        [32] = "P2000",
        [33] = "MP7",
        [34] = "MP9",
        [35] = "Nova",
        [36] = "P250",
        [38] = "SCAR-20",
        [39] = "SG 553",
        [40] = "SSG 08",
        [42] = "Knife",
        [43] = "Flashbang",
        [44] = "HE Grenade",
        [45] = "Smoke Grenade",
        [46] = "Molotov",
        [47] = "Decoy Grenade",
        [48] = "Incendiary Grenade",
        [49] = "C4 Explosive",
        [59] = "Knife",
        [60] = "M4A1-S",
        [61] = "USP-S",
        [63] = "CZ75-Auto",
        [64] = "R8 Revolver",
        [500] = "Bayonet",
        [503] = "Classic Knife",
        [505] = "Flip Knife",
        [506] = "Gut Knife",
        [507] = "Karambit",
        [508] = "M9 Bayonet",
        [509] = "Huntsman Knife",
        [512] = "Falchion Knife",
        [514] = "Bowie Knife",
        [515] = "Butterfly Knife",
        [516] = "Shadow Daggers",
        [517] = "Paracord Knife",
        [518] = "Survival Knife",
        [519] = "Ursus Knife",
        [520] = "Navaja Knife",
        [521] = "Nomad Knife",
        [522] = "Stiletto Knife",
        [523] = "Talon Knife",
        [525] = "Skeleton Knife",
        [526] = "Kukri Knife",
        [1348] = "Sealed Graffiti",
        [1349] = "Graffiti",
    };

    public static readonly Dictionary<uint, string> SpecialItems = new()
    {
        [1201] = "Storage Unit",
    };

    public static readonly Dictionary<uint, string> FallbackIcons = new()
    {
        [1201] = "i0CoZ81Ui0m-9KwlBY1L_18myuGuq1wfhWSaZgMttyVfPaERSR0Wqmu7LAocGJG51EejH_XV0MGkITXE5AB094KtuwG0Exv1yMfkqXcCtvT_MPw5JPTKV2bDk7Z3sudtHSjr2w0ptCMWPT2u",
    };

    public static readonly Dictionary<uint, string> WeaponEntityNames = new()
    {
        [1] = "weapon_deagle",
        [2] = "weapon_elite",
        [3] = "weapon_fiveseven",
        [4] = "weapon_glock",
        [7] = "weapon_ak47",
        [8] = "weapon_aug",
        [9] = "weapon_awp",
        [10] = "weapon_famas",
        [11] = "weapon_g3sg1",
        [13] = "weapon_galilar",
        [14] = "weapon_m249",
        [16] = "weapon_m4a1",
        [17] = "weapon_mac10",
        [19] = "weapon_p90",
        [23] = "weapon_mp5sd",
        [24] = "weapon_ump45",
        [25] = "weapon_xm1014",
        [26] = "weapon_bizon",
        [27] = "weapon_mag7",
        [28] = "weapon_negev",
        [29] = "weapon_sawedoff",
        [30] = "weapon_tec9",
        [32] = "weapon_hkp2000",
        [33] = "weapon_mp7",
        [34] = "weapon_mp9",
        [35] = "weapon_nova",
        [36] = "weapon_p250",
        [38] = "weapon_scar20",
        [39] = "weapon_sg556",
        [40] = "weapon_ssg08",
        [42] = "weapon_knife",
        [43] = "weapon_flashbang",
        [59] = "weapon_knife",
        [60] = "weapon_m4a1_silencer",
        [61] = "weapon_usp_silencer",
        [63] = "weapon_cz75a",
        [64] = "weapon_revolver",
        [500] = "weapon_knife_bayonet",
        [503] = "weapon_knife_css",
        [505] = "weapon_knife_flip",
        [506] = "weapon_knife_gut",
        [507] = "weapon_knife_karambit",
        [508] = "weapon_knife_m9_bayonet",
        [509] = "weapon_knife_tactical",
        [512] = "weapon_knife_falchion",
        [514] = "weapon_knife_survival_bowie",
        [515] = "weapon_knife_butterfly",
        [516] = "weapon_knife_push",
        [517] = "weapon_knife_cord",
        [518] = "weapon_knife_canis",
        [519] = "weapon_knife_ursus",
        [520] = "weapon_knife_gypsy_jackknife",
        [521] = "weapon_knife_outdoor",
        [522] = "weapon_knife_stiletto",
        [523] = "weapon_knife_widowmaker",
        [525] = "weapon_knife_skeleton",
        [526] = "weapon_knife_kukri",
    };

    // Weapons that can have paint kits applied (exclude grenades, zeus, C4, etc.)
    public static readonly HashSet<uint> SkinnableDefIndices =
    [
        1, 2, 3, 4, 7, 8, 9, 10, 11, 13, 14, 16, 17, 19, 23, 24, 25, 26, 27, 28, 29, 30,
        32, 33, 34, 35, 36, 38, 39, 40, 60, 61, 63, 64,
        500, 503, 505, 506, 507, 508, 509, 512, 514, 515, 516, 517, 518, 519, 520, 521, 522, 523, 525, 526
    ];

    /// <summary>Per-knife paint kit indices (sourced from @ianlucas/cs2-lib).</summary>
    public static readonly Dictionary<uint, int[]> KnifePaintKitsByDef = new()
    {
        [500] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 410, 413, 414, 415, 416, 417, 418, 419, 420, 421, 558, 563, 568, 569, 570, 571, 572, 573, 578, 580],
        [503] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 143, 175, 735],
        [505] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 410, 413, 414, 415, 416, 417, 418, 419, 420, 421, 559, 564, 568, 569, 570, 571, 572, 574, 578, 580],
        [506] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 410, 413, 414, 415, 416, 417, 418, 419, 420, 421, 560, 565, 568, 569, 570, 571, 572, 575, 578, 580],
        [507] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 410, 413, 414, 415, 416, 417, 418, 419, 420, 421, 561, 566, 568, 569, 570, 571, 572, 576, 578, 582],
        [508] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 411, 413, 414, 415, 416, 417, 418, 419, 420, 421, 562, 567, 568, 569, 570, 571, 572, 577, 579, 581],
        [509] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 143, 175, 409, 411, 413, 414, 415, 416, 417, 418, 419, 420, 421, 568, 569, 570, 571, 572, 579, 581, 620, 1107, 1112, 1117],
        [512] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 143, 175, 409, 411, 413, 414, 415, 416, 417, 418, 419, 420, 421, 568, 569, 570, 571, 572, 579, 581, 621, 1106, 1111, 1116],
        [514] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 411, 413, 414, 415, 416, 417, 418, 419, 420, 421, 568, 569, 570, 571, 572, 579, 581, 1104, 1109, 1114],
        [515] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 411, 413, 414, 415, 418, 420, 421, 568, 569, 570, 571, 572, 579, 581, 617, 618, 619, 1105, 1110, 1115],
        [516] = [5, 12, 38, 40, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 411, 413, 414, 415, 418, 420, 421, 568, 569, 570, 571, 572, 579, 581, 617, 618, 619, 1108, 1113, 1118],
        [517] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 143, 175, 409, 410, 413, 414, 415, 416, 417, 418, 419, 420, 421, 621, 735],
        [518] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 410, 413, 414, 415, 416, 417, 418, 419, 420, 421, 735],
        [519] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 413, 414, 415, 416, 417, 418, 419, 420, 421, 735, 857],
        [520] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 413, 414, 415, 416, 417, 418, 419, 420, 421, 735, 857],
        [521] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 410, 413, 414, 415, 416, 417, 418, 419, 420, 421, 735],
        [522] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 413, 414, 415, 416, 417, 418, 419, 420, 421, 735, 857],
        [523] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 414, 415, 416, 417, 735, 852, 853, 854, 855, 856, 858],
        [525] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 98, 143, 175, 409, 410, 413, 414, 415, 416, 417, 418, 419, 420, 421, 735],
        [526] = [5, 12, 38, 42, 43, 44, 59, 72, 77, 143, 175, 735],
    };

    public static bool IsKnife(uint defIndex) =>
        defIndex is 42 or 59 or (>= 500 and <= 526);

    public static bool IsGlove(uint defIndex) =>
        defIndex is 4725 or 5027 or (>= 5030 and <= 5035);

    public static string GetExteriorString(float wear) => wear switch
    {
        < 0.07f => "Factory New",
        < 0.15f => "Minimal Wear",
        < 0.38f => "Field-Tested",
        < 0.45f => "Well-Worn",
        _ => "Battle-Scarred"
    };
}
