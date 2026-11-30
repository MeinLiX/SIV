namespace SIV.Application.DTOs;

public enum MarketPricePriority
{
    /// <summary>Explicit single-item refresh or hovered item.</summary>
    Immediate = 0,

    /// <summary>Items currently visible in the Inventory or active Casket viewport.</summary>
    Visible = 1,

    /// <summary>Small prefetch buffer around the viewport or active casket remainder.</summary>
    Prefetch = 2,

    /// <summary>Manual full-inventory or full-casket background fetch.</summary>
    Background = 3
}
