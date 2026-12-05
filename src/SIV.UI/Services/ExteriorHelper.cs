using SIV.Domain.Enums;

namespace SIV.UI.Services;

public static class ExteriorHelper
{
    public static ItemExterior FromWear(float wear) => wear switch
    {
        < 0.07f => ItemExterior.FactoryNew,
        < 0.15f => ItemExterior.MinimalWear,
        < 0.38f => ItemExterior.FieldTested,
        < 0.45f => ItemExterior.WellWorn,
        _ => ItemExterior.BattleScarred
    };

    public static string GetDisplayName(ItemExterior exterior) => exterior switch
    {
        ItemExterior.FactoryNew => "Factory New",
        ItemExterior.MinimalWear => "Minimal Wear",
        ItemExterior.FieldTested => "Field-Tested",
        ItemExterior.WellWorn => "Well-Worn",
        ItemExterior.BattleScarred => "Battle-Scarred",
        _ => string.Empty
    };

    public static string GetDisplayName(float wear) => GetDisplayName(FromWear(wear));

    public static string GetColor(ItemExterior exterior) => exterior switch
    {
        ItemExterior.FactoryNew => "#4CAF50",
        ItemExterior.MinimalWear => "#8BC34A",
        ItemExterior.FieldTested => "#FFC107",
        ItemExterior.WellWorn => "#FF9800",
        ItemExterior.BattleScarred => "#F44336",
        _ => string.Empty
    };

    public static string GetColor(float wear) => GetColor(FromWear(wear));
}
