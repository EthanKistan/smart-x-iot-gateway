using SmartX.Core.Models;

namespace SmartX.Client.Services;

/// <summary>
/// What the operator had set up on the Command Stream page: the search, the filters, the
/// selected device and its time range. It lives for the whole browser session rather than the
/// page, so going off to the grid or the issue board and coming back puts everything back as
/// it was instead of starting again.
/// </summary>
public sealed class CommandStreamState
{
    public string Query { get; set; } = "";
    public SensorCategory? Category { get; set; }
    public string StateFilter { get; set; } = "all";
    public string? SelectedMac { get; set; }
    public int RangeMinutes { get; set; } = 15;
    public string SimulateMac { get; set; } = "";
}
