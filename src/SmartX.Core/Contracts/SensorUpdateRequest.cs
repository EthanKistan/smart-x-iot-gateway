using System.ComponentModel.DataAnnotations;
using SmartX.Core.Models;

namespace SmartX.Core.Contracts;

/// <summary>
/// Edits to an existing registration. The MAC address is the identity and lives in the
/// route, not here. Metric and unit are deliberately absent: the rolling window and the
/// batch buffer are built around the unit, so changing it mid-stream would put mixed units
/// in the same window. A node that genuinely changes what it measures is deregistered and
/// registered again.
/// </summary>
public sealed class SensorUpdateRequest
{
    [Required, StringLength(60, MinimumLength = 2)]
    public string DisplayName { get; set; } = "";

    [Required, StringLength(120, MinimumLength = 2)]
    [RegularExpression(LocationRule.Pattern, ErrorMessage = LocationRule.Message)]
    public string Location { get; set; } = "";

    public SensorCategory Category { get; set; } = SensorCategory.Environmental;

    public double ExpectedMin { get; set; }
    public double ExpectedMax { get; set; } = 100d;

    [StringLength(400)]
    public string? Notes { get; set; }
}
