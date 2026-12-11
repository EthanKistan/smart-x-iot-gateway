using SmartX.Core.Contracts;

namespace SmartX.Client.Services;

/// <summary>The three tabs of the Sensor Data Ingestion page.</summary>
public enum IngestionTab { Grid, Registry, Diagnostics }

/// <summary>
/// What the operator had open on the Sensor Data Ingestion page: the tab, the selected tile, a
/// half-filled registration form, and the diagnostics inputs and their last results. Like
/// <see cref="CommandStreamState"/>, it lives for the whole browser session rather than the
/// page, so going to the command stream or the dashboard and coming back resumes where the
/// operator left off.
/// </summary>
public sealed class IngestionState
{
    public IngestionTab Tab { get; set; } = IngestionTab.Grid;
    public string? SelectedMac { get; set; }

    // Null until the form is first shown; the page fills in its defaults.
    public SensorRegistrationRequest? Registration { get; set; }
    public string? EditingMac { get; set; }
    public string UploadMac { get; set; } = "";

    public string BurstMac { get; set; } = "";
    public string BurstText { get; set; } = "48.1, 47.9, 48.4, 49.0, 61.2";
    public BatchIngestResultDto? BurstResult { get; set; }

    public string LeftMac { get; set; } = "";
    public string RightMac { get; set; } = "";
    public AggregationResultDto? Aggregate { get; set; }

    public DeploymentValidationDto? Validation { get; set; }
}
