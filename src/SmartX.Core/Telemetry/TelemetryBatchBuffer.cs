namespace SmartX.Core.Telemetry;

/// <summary>
/// Landing zone for raw telemetry arriving from a device in bursts.
/// </summary>
/// <remarks>
/// <para>
/// A device flushes whatever it buffered since its last uplink, so burst sizes vary. A jagged
/// array suits that: each row is sized independently, so a 4-sample burst costs 4 slots instead
/// of being padded to the widest burst seen. The buffer keeps the most recent bursts as a
/// rolling history, oldest first, so the rows really are different lengths side by side.
/// </para>
/// <para>
/// Once the data is to be compared slot by slot across bursts, the rectangular form is the
/// better one, which is what <see cref="BuildAlignedWindow"/> produces. Each new burst is also
/// promoted into <see cref="List{T}"/> form by <see cref="PromoteLatest"/>, which is what the
/// rest of the pipeline consumes.
/// </para>
/// <para>Not thread-safe on its own; the owner serialises access per device.</para>
/// </remarks>
public sealed class TelemetryBatchBuffer
{
    private readonly int _maxBatches;
    private readonly double[][] _batches;
    private readonly DateTimeOffset[] _batchTimestamps;
    private int _batchCount;

    /// <summary>Spacing given to samples within one burst, so their timestamps stay in order.</summary>
    public static readonly TimeSpan SampleSpacing = TimeSpan.FromMilliseconds(50);

    public TelemetryBatchBuffer(string deviceId, string unit, int maxBatches = 16)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatches, 1);

        DeviceId = deviceId;
        Unit = unit;
        _maxBatches = maxBatches;
        _batches = new double[maxBatches][];
        _batchTimestamps = new DateTimeOffset[maxBatches];
    }

    public string DeviceId { get; }
    public string Unit { get; }
    public int BatchCount => _batchCount;
    public int Capacity => _maxBatches;

    /// <summary>Samples currently held across every staged burst.</summary>
    public int TotalSamples { get; private set; }

    /// <summary>Lifetime number of bursts staged, including those since shifted out.</summary>
    public long BurstsStaged { get; private set; }

    /// <summary>Stages one uplink burst. The oldest burst is shifted out once the window is full.</summary>
    public void StageBatch(ReadOnlySpan<double> samples, DateTimeOffset capturedAt)
    {
        if (samples.IsEmpty) return;

        if (_batchCount == _maxBatches)
        {
            // Drop the oldest row; rows are references, so this moves pointers, not payloads.
            TotalSamples -= _batches[0].Length;
            Array.Copy(_batches, 1, _batches, 0, _maxBatches - 1);
            Array.Copy(_batchTimestamps, 1, _batchTimestamps, 0, _maxBatches - 1);
            _batchCount--;
        }

        var row = new double[samples.Length];
        samples.CopyTo(row);
        _batches[_batchCount] = row;
        _batchTimestamps[_batchCount] = capturedAt;
        _batchCount++;
        TotalSamples += row.Length;
        BurstsStaged++;
    }

    public void StageBatch(double[] samples, DateTimeOffset capturedAt) =>
        StageBatch(samples.AsSpan(), capturedAt);

    /// <summary>Read-only view of the jagged staging area, oldest burst first.</summary>
    public ReadOnlySpan<double[]> Batches => _batches.AsSpan(0, _batchCount);

    /// <summary>Length of the longest of the most recent <paramref name="rows"/> bursts.</summary>
    public int LongestRow(int rows)
    {
        var take = Math.Min(rows, _batchCount);
        var longest = 0;
        for (var r = _batchCount - take; r < _batchCount; r++)
        {
            if (_batches[r].Length > longest) longest = _batches[r].Length;
        }
        return longest;
    }

    /// <summary>
    /// Projects the most recent bursts into a rectangular <c>double[,]</c>. Short rows are
    /// padded with their own mean rather than zero, which would drag the column stats down.
    /// </summary>
    public double[,] BuildAlignedWindow(int rows, int columns)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);

        var take = Math.Min(rows, _batchCount);
        var window = new double[take, columns];
        var start = _batchCount - take;

        for (var r = 0; r < take; r++)
        {
            var source = _batches[start + r];
            var fill = source.Length == 0 ? 0d : source.Average();

            for (var c = 0; c < columns; c++)
            {
                window[r, c] = c < source.Length ? source[c] : fill;
            }
        }

        return window;
    }

    /// <summary>Per-slot mean down the columns of an aligned window.</summary>
    public static double[] ColumnMeans(double[,] window)
    {
        var rows = window.GetLength(0);
        var columns = window.GetLength(1);
        var means = new double[columns];
        if (rows == 0) return means;

        for (var c = 0; c < columns; c++)
        {
            var sum = 0d;
            for (var r = 0; r < rows; r++) sum += window[r, c];
            means[c] = sum / rows;
        }

        return means;
    }

    /// <summary>
    /// Promotes the newest burst into <see cref="List{T}"/> form for the rest of the pipeline.
    /// The raw row stays in the jagged history, so later windows can still align against it.
    /// </summary>
    public List<SensorReading> PromoteLatest()
    {
        if (_batchCount == 0) return [];

        var row = _batches[_batchCount - 1];
        var stamp = _batchTimestamps[_batchCount - 1];
        var readings = new List<SensorReading>(row.Length);

        for (var c = 0; c < row.Length; c++)
        {
            // The burst was flushed at `stamp`, so its samples were taken in the moments before.
            readings.Add(new SensorReading(row[c], Unit, stamp - SampleSpacing * (row.Length - 1 - c)));
        }

        return readings;
    }
}
