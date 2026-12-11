using System.ComponentModel.DataAnnotations;
using SmartX.Core.Commands;
using SmartX.Core.Insights;
using SmartX.Core.Models;
using SmartX.Core.Streaming;

namespace SmartX.Core.Contracts;

/// <summary>Which lane a packet went through the ingestion pipeline in.</summary>
public enum PipelineLane
{
    Standard = 0,
    Priority = 1
}

public sealed record ProcessedPacketDto(
    long Sequence,
    string MacAddress,
    string DisplayName,
    PipelineLane Lane,
    string Value,
    HealthState State,
    DateTimeOffset ProcessedAt,
    double WaitMs);

public sealed record PipelineStatsDto(
    int StandardDepth,
    int PriorityDepth,
    int PeakStandardDepth,
    long StandardProcessed,
    long PriorityProcessed,
    double StandardAvgWaitMs,
    double PriorityAvgWaitMs,
    long Rejected,
    IReadOnlyList<ProcessedPacketDto> Recent);

public sealed record ActuatorDto(
    string MacAddress,
    string DisplayName,
    SensorCategory Category,
    string Location,
    bool IsOn,
    string OnLabel,
    string OffLabel,
    DateTimeOffset? ChangedAt,
    string? ChangedBy);

public sealed class CommandRequest
{
    [Required, RegularExpression(OperatorNameRule.Pattern, ErrorMessage = OperatorNameRule.Message)]
    public string OperatorName { get; set; } = "";

    /// <summary>The device to act on. Not used by the bulk actions.</summary>
    public string? MacAddress { get; set; }

    public CommandAction Action { get; set; } = CommandAction.Toggle;
}

public sealed class UndoRequest
{
    [Required, RegularExpression(OperatorNameRule.Pattern, ErrorMessage = OperatorNameRule.Message)]
    public string OperatorName { get; set; } = "";
}

public sealed record CommandResultDto(CommandRecord Command, string Message, int HistoryDepth);

public sealed class SimulateAlertRequest
{
    [Required]
    public string MacAddress { get; set; } = "";

    /// <summary>Ordinary packets queued first, so the critical one has a queue to jump.</summary>
    [Range(0, 2000)]
    public int BackgroundLoad { get; set; } = 300;
}

public sealed record SimulateAlertResultDto(
    string MacAddress,
    string DisplayName,
    string CriticalValue,
    double PriorityWaitMs,
    int StandardQueuedAhead,
    int StandardStillQueuedWhenProcessed,
    string Message);

public enum InsightKind
{
    Forecast = 0,
    RepeatOffender = 1,
    Disconnected = 2
}

public sealed record InsightDto(
    string MacAddress,
    string DisplayName,
    InsightKind Kind,
    string Message,
    double Urgency);

public sealed record StreamDeviceDto(
    string MacAddress,
    string DisplayName,
    SensorCategory Category,
    string Location,
    HealthState State,
    double LatestValue,
    string Unit,
    string Headline,
    bool Commandable,
    bool? IsOn,
    bool Alerting,
    double[] Sparkline);

public sealed record DeviceSearchResultDto(
    string? Query,
    int Total,
    IReadOnlyList<StreamDeviceDto> Devices);

public sealed record TimelineDto(
    string MacAddress,
    string DisplayName,
    string Unit,
    double ExpectedMin,
    double ExpectedMax,
    DateTimeOffset From,
    DateTimeOffset To,
    int StoredPoints,
    IReadOnlyList<TimelinePoint> Points);

/// <summary>Everything the Real-Time Command Stream page shows, in one round trip.</summary>
public sealed record StreamOverviewDto(
    DateTimeOffset GeneratedAt,
    PipelineStatsDto Pipeline,
    IReadOnlyList<ActuatorDto> Actuators,
    IReadOnlyList<CommandRecord> History,
    IReadOnlyList<string> DisconnectedNodes,
    IReadOnlyList<string> FaultedNodes,
    long SuppressedDuplicates,
    IReadOnlyList<StreamAlert> RecentAlerts,
    IReadOnlyList<Suggestion> Suggestions,
    IReadOnlyList<InsightDto> Insights,
    IReadOnlyList<ObservedAction> RecentActions);
