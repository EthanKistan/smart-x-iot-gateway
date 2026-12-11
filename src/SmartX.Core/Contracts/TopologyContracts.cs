using SmartX.Core.Models;
using SmartX.Core.Streaming;

namespace SmartX.Core.Contracts;

/// <summary>What the AVL tree's range query cost.</summary>
public sealed record TreeCostDto(int NodesVisited, int NodeCount, int Height, double Microseconds);

/// <summary>What the same window cost as a linear scan over every stored reading.</summary>
public sealed record ScanCostDto(int ItemsChecked, int Matched, double Microseconds);

/// <summary>
/// The historical telemetry log for one sensor: a page of its readings in a time window, a
/// summary of the whole window, and the tree-versus-scan comparison.
/// </summary>
/// <param name="From">Window start, on the operators' clock (UTC+2).</param>
/// <param name="To">Window end, on the operators' clock (UTC+2).</param>
/// <param name="Total">Readings in the whole window; <paramref name="Points"/> is one page of them.</param>
/// <param name="StoredPoints">Readings held in this sensor's tree.</param>
/// <param name="HistoryComplete">False while the archive is still loading at startup.</param>
public sealed record HistoryQueryDto(
    string MacAddress,
    string DisplayName,
    string Unit,
    double ExpectedMin,
    double ExpectedMax,
    DateTimeOffset From,
    DateTimeOffset To,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<TimelinePoint> Points,
    double? Min,
    double? Max,
    double? Average,
    TreeCostDto Tree,
    ScanCostDto Scan,
    int StoredPoints,
    bool HistoryComplete,
    string? HistoryNote);

// ---------------------------------------------------------------- the mesh graph

/// <summary>Why a node is or is not carrying traffic.</summary>
public enum MeshNodeStatus
{
    /// <summary>Working, with a route to the gateway.</summary>
    Online,
    /// <summary>Marked as failed by an operator's simulation.</summary>
    Failed,
    /// <summary>No reading for longer than the silence limit.</summary>
    Offline,
    /// <summary>Working, but every route to the gateway passes through a node that is down.</summary>
    Unreachable
}

/// <summary>One vertex of the mesh: a node on the site plan and its state.</summary>
/// <param name="Hops">Fewest hops to the gateway; null when it has no route.</param>
/// <param name="Via">The next node towards the gateway on that route.</param>
/// <param name="IsArticulationPoint">Losing this node would cut others off.</param>
/// <param name="Island">For an unreachable node, which cut-off group it is in (1, 2, ...).</param>
public sealed record MeshNodeDto(
    string MacAddress,
    string DisplayName,
    string Location,
    SensorCategory? Category,
    bool IsGateway,
    double X,
    double Y,
    MeshNodeStatus Status,
    int? Hops,
    string? Via,
    bool IsArticulationPoint,
    int? Island);

/// <summary>One edge of the mesh: a wireless link.</summary>
/// <param name="InBackbone">Chosen by Prim's minimum spanning tree.</param>
/// <param name="Active">Both ends are up, so the link can carry traffic.</param>
public sealed record MeshLinkDto(
    string From,
    string To,
    double DistanceMetres,
    double CostMilliwatts,
    bool InBackbone,
    bool Active);

/// <summary>A minimum spanning tree (or forest) and what it cost to find.</summary>
public sealed record SpanningTreeDto(
    string Algorithm,
    int Links,
    double TotalCostMilliwatts,
    int Trees,
    int EdgesConsidered,
    double Microseconds);

/// <summary>The whole mesh: nodes, links, the power-efficient backbone, and what is down.</summary>
/// <param name="Failed">Nodes the request asked to treat as failed.</param>
/// <param name="ActiveLinksCostMilliwatts">Power if every working link were kept up, for comparison with the backbone.</param>
/// <param name="TreesAgree">Prim and Kruskal found the same minimum total.</param>
/// <param name="Islands">Groups of working nodes cut off from the gateway.</param>
/// <param name="SinglePointsOfFailure">Working nodes whose loss would cut others off.</param>
public sealed record MeshTopologyDto(
    string GatewayMac,
    double RadioRangeMetres,
    int OfflineAfterSeconds,
    IReadOnlyList<MeshNodeDto> Nodes,
    IReadOnlyList<MeshLinkDto> Links,
    IReadOnlyList<string> Failed,
    int Reachable,
    int Down,
    IReadOnlyList<IReadOnlyList<string>> Islands,
    IReadOnlyList<string> SinglePointsOfFailure,
    SpanningTreeDto Prim,
    SpanningTreeDto Kruskal,
    bool TreesAgree,
    double ActiveLinksCostMilliwatts,
    int BfsEdgesExamined,
    double BfsMicroseconds);

/// <summary>A stop on a route.</summary>
public sealed record RouteStopDto(string MacAddress, string DisplayName);

/// <summary>A route from a node to the gateway, node first.</summary>
public sealed record MeshRouteDto(IReadOnlyList<RouteStopDto> Stops, int Hops, double CostMilliwatts);

/// <summary>How a node's data reaches the gateway.</summary>
/// <param name="FewestHops">Breadth-first search's route through the working mesh.</param>
/// <param name="Backbone">The route along the minimum spanning tree, the links the mesh keeps powered.</param>
/// <param name="Usual">The fewest-hops route with no simulated failures, to compare against.</param>
/// <param name="Rerouted">A simulated failure forced traffic off its usual route.</param>
public sealed record MeshRouteReportDto(
    string MacAddress,
    string DisplayName,
    MeshNodeStatus Status,
    MeshRouteDto? FewestHops,
    MeshRouteDto? Backbone,
    MeshRouteDto? Usual,
    bool Rerouted,
    string Note);
