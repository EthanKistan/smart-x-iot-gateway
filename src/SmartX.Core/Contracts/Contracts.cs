using System.ComponentModel.DataAnnotations;
using SmartX.Core.Engagement;
using SmartX.Core.Models;

namespace SmartX.Core.Contracts;

/// <summary>Payload kinds the gateway accepts, mapped to a concrete <c>TelemetryPacket&lt;T&gt;</c>.</summary>
public enum PayloadKind
{
    Float = 0,
    Integer = 1,
    Boolean = 2
}

/// <summary>
/// A location is up to three tiers — Facility / Zone / Sub-Zone — because that is all the
/// deployment tree has. A fourth segment would land a Sub-Zone inside a Sub-Zone, which the
/// recursive validator rightly rejects, so it is refused here before it can be saved.
/// </summary>
internal static class LocationRule
{
    public const string Pattern = @"^\s*[^/\s][^/]*(/\s*[^/\s][^/]*){0,2}$";
    public const string Message = "Use up to three tiers separated by '/', e.g. Facility A / Zone 1 / Sub-Zone B.";
}

public sealed class SensorRegistrationRequest
{
    [Required]
    [RegularExpression(
        "^([0-9A-Fa-f]{2}[:-]){5}([0-9A-Fa-f]{2})$",
        ErrorMessage = "MAC address must look like AA:BB:CC:DD:EE:FF.")]
    public string MacAddress { get; set; } = "";

    [Required, StringLength(60, MinimumLength = 2)]
    public string DisplayName { get; set; } = "";

    [Required, StringLength(120, MinimumLength = 2)]
    [RegularExpression(LocationRule.Pattern, ErrorMessage = LocationRule.Message)]
    public string Location { get; set; } = "";

    public SensorCategory Category { get; set; } = SensorCategory.Environmental;

    [Required, StringLength(40, MinimumLength = 1)]
    public string Metric { get; set; } = "value";

    // Required: every reading carries its unit, and the unit-checked operators refuse a blank
    // one, so a node registered without it could never accept telemetry.
    [Required(ErrorMessage = "Give the unit the node reports in, e.g. %, W or state.")]
    [StringLength(12, MinimumLength = 1)]
    public string Unit { get; set; } = "";

    public double ExpectedMin { get; set; }
    public double ExpectedMax { get; set; } = 100d;

    [StringLength(400)]
    public string? Notes { get; set; }
}

public sealed record AttachmentDto(
    string Id,
    string FileName,
    string ContentType,
    long SizeBytes,
    DateTimeOffset UploadedAt,
    string Sha256,
    string DownloadUrl);

public sealed record SensorProfileDto(
    string MacAddress,
    string DisplayName,
    string Location,
    SensorCategory Category,
    string Metric,
    string Unit,
    double ExpectedMin,
    double ExpectedMax,
    DateTimeOffset RegisteredAt,
    string? Notes,
    IReadOnlyList<AttachmentDto> Attachments,
    string? DeploymentPath);

/// <summary>A single reading pushed at the gateway, mirroring one ESP32 uplink.</summary>
public sealed class TelemetryIngestRequest : IValidatableObject
{
    [Required]
    public string MacAddress { get; set; } = "";

    public PayloadKind Kind { get; set; } = PayloadKind.Float;

    /// <summary>Largest magnitude a reading may have. Well past any real sensor, well inside float.</summary>
    public const double MaxMagnitude = 1_000_000_000d;

    /// <summary>Used for <see cref="PayloadKind.Float"/> and <see cref="PayloadKind.Integer"/>.</summary>
    [Range(-MaxMagnitude, MaxMagnitude, ErrorMessage = "The reading is outside the range a sensor can report.")]
    public double NumericValue { get; set; }

    /// <summary>
    /// A value larger than <c>float</c> holds becomes infinity on the way in, and one infinite
    /// reading in a rolling window poisons every statistic over it.
    /// </summary>
    public static bool IsPlausible(double value) => double.IsFinite(value) && Math.Abs(value) <= MaxMagnitude;

    /// <summary>How far ahead of the gateway's clock a device's clock may run.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A reading stamped in the future would make its node look freshly heard from until that
    /// moment arrives, so it could never be marked offline. Small skew is normal; more is refused.
    /// </summary>
    public static bool IsPlausibleTime(DateTimeOffset? capturedAt) =>
        capturedAt is null || capturedAt.Value <= DateTimeOffset.UtcNow + MaxClockSkew;

    /// <summary>Used for <see cref="PayloadKind.Boolean"/>.</summary>
    public bool BooleanValue { get; set; }

    public DateTimeOffset? CapturedAt { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IsPlausibleTime(CapturedAt))
        {
            yield return new ValidationResult(
                "The reading is stamped in the future. Check the device clock.", [nameof(CapturedAt)]);
        }
    }
}

/// <summary>A burst of raw samples, staged through the jagged-array buffer before promotion.</summary>
public sealed class TelemetryBatchRequest : IValidatableObject
{
    [Required]
    public string MacAddress { get; set; } = "";

    [Required, MinLength(1)]
    public double[] Samples { get; set; } = [];

    public DateTimeOffset? CapturedAt { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var bad = Array.FindIndex(Samples, s => !TelemetryIngestRequest.IsPlausible(s));
        if (bad >= 0)
        {
            yield return new ValidationResult(
                $"Sample {bad + 1} is outside the range a sensor can report.", [nameof(Samples)]);
        }

        if (!TelemetryIngestRequest.IsPlausibleTime(CapturedAt))
        {
            yield return new ValidationResult(
                "The burst is stamped in the future. Check the device clock.", [nameof(CapturedAt)]);
        }
    }
}

public sealed record IngestResultDto(
    string MacAddress,
    string Metric,
    string FormattedValue,
    string PayloadTypeName,
    TelemetryQualityDto Quality,
    HealthState State,
    double SignalIntegrityScore,
    int CleanStreak,
    // Change from the device's previous reading, computed by TelemetryPacket.Delta<T>; null for
    // the first reading and for boolean payloads, which have no arithmetic.
    string? ChangeSincePrevious = null);

public enum TelemetryQualityDto
{
    Good = 0,
    Suspect = 1,
    Stale = 2,
    Rejected = 3
}

/// <summary>Everything the Signal Integrity Pulse Grid renders in one round trip.</summary>
public sealed record PulseGridDto(
    DateTimeOffset GeneratedAt,
    int DeviceCount,
    long TotalPackets,
    double FleetIntegrityScore,
    int NominalCount,
    int DegradedCount,
    int OfflineCount,
    IReadOnlyList<DeviceHealthSnapshot> Devices,
    IReadOnlyList<DeviceHealthSnapshot> TriageFeed);

/// <summary>Aggregation demo: adds two registered meters via the overloaded <c>+</c> operator.</summary>
public sealed record AggregationResultDto(
    string LeftMac,
    string RightMac,
    string LeftValue,
    string RightValue,
    string SumValue,
    string DeltaValue,
    bool LeftExceedsRight,
    string Unit,
    string Explanation,
    // The same pair summed as TelemetryPacket<double> through TelemetryPacket.Aggregate<T>.
    string? PacketAggregate = null);

public sealed record ValidationIssueDto(string Path, string Rule, string Detail, bool IsFatal);

public sealed record DeploymentValidationDto(
    bool IsValid,
    int NodesVisited,
    int MaxDepthReached,
    int DeviceCount,
    string RenderedTree,
    IReadOnlyList<ValidationIssueDto> Issues,
    IReadOnlyList<string> LeafPaths);

public sealed record BatchIngestResultDto(
    string MacAddress,
    int BatchesStaged,
    int SamplesStaged,
    int ReadingsPromoted,
    int WindowRows,
    int WindowColumns,
    double[] ColumnMeans,
    string Explanation,
    // Lengths of the bursts in the aligned window, oldest first: the jagged rows themselves.
    int[]? RowLengths = null,
    int TotalPromoted = 0);
