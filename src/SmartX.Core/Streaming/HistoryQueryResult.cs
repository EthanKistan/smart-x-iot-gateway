using SmartX.Core.Trees;

namespace SmartX.Core.Streaming;

/// <summary>
/// One sensor's readings in a time window, and what it cost to find them two ways: with the AVL
/// tree's range query, and with a linear scan over the same readings.
/// </summary>
/// <param name="Total">Readings in the window.</param>
/// <param name="Points">The requested page of those readings, oldest first.</param>
/// <param name="Tree">Nodes the tree query visited, with the tree's size and height.</param>
/// <param name="TreeMicroseconds">Time taken by the tree query.</param>
/// <param name="ScanChecked">Readings the linear scan had to compare.</param>
/// <param name="ScanMatched">Readings the scan found; always equal to <paramref name="Total"/>.</param>
/// <param name="ScanMicroseconds">Time taken by the linear scan.</param>
/// <param name="StoredPoints">Readings held for this sensor.</param>
public sealed record HistoryQueryResult(
    int Total,
    IReadOnlyList<TimelinePoint> Points,
    double? Min,
    double? Max,
    double? Average,
    TreeQueryStats Tree,
    double TreeMicroseconds,
    int ScanChecked,
    int ScanMatched,
    double ScanMicroseconds,
    int StoredPoints)
{
    public static readonly HistoryQueryResult Empty = new(0, [], null, null, null, default, 0, 0, 0, 0, 0);
}
