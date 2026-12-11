using SmartX.Core.Models;

namespace SmartX.Client.Services;

/// <summary>Display text for a sensor category, shared by the tiles, chips and forms.</summary>
public static class CategoryText
{
    public static string Label(this SensorCategory category) => category switch
    {
        SensorCategory.PowerConsumption => "Power consumption",
        SensorCategory.StructuralIntegrity => "Structural integrity",
        SensorCategory.NetworkRelay => "Network relay",
        _ => category.ToString()
    };
}
