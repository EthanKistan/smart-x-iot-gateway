using System.Globalization;

namespace SmartX.Core.Telemetry;

/// <summary>
/// A single unit-aware measurement. Declared as a <c>readonly struct</c> so batches of
/// readings stay on the stack / in contiguous arrays rather than becoming thousands of
/// short-lived heap allocations on a resource-constrained gateway.
/// </summary>
public readonly struct SensorReading : IEquatable<SensorReading>, IComparable<SensorReading>
{
    public double Value { get; }
    public string Unit { get; }
    public DateTimeOffset CapturedAt { get; }

    /// <summary>How many raw samples this reading represents, so that aggregates stay traceable.</summary>
    public int SampleCount { get; }

    public SensorReading(double value, string unit, DateTimeOffset capturedAt, int sampleCount = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(unit);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleCount, 1);

        Value = value;
        Unit = unit;
        CapturedAt = capturedAt;
        SampleCount = sampleCount;
    }

    public static SensorReading Empty(string unit) => new(0d, unit, DateTimeOffset.UnixEpoch);

    /// <summary>Mean of the samples folded into this reading.</summary>
    public double Mean => Value / SampleCount;

    // Aggregate two compatible readings, e.g. total draw of two smart meters:
    //   var siteLoad = meterA + meterB;
    public static SensorReading operator +(SensorReading left, SensorReading right)
    {
        GuardCompatible(left, right, "+");
        return new SensorReading(
            left.Value + right.Value,
            left.Unit,
            Later(left.CapturedAt, right.CapturedAt),
            left.SampleCount + right.SampleCount);
    }

    /// <summary>Delta between two readings. The result carries the later timestamp so a
    /// delta can be charted on the same timeline as the raw series.</summary>
    public static SensorReading operator -(SensorReading left, SensorReading right)
    {
        GuardCompatible(left, right, "-");
        return new SensorReading(
            left.Value - right.Value,
            left.Unit,
            Later(left.CapturedAt, right.CapturedAt),
            Math.Max(left.SampleCount, right.SampleCount));
    }

    /// <summary>Scales a reading, used for unit conversion and duty-cycle weighting.</summary>
    public static SensorReading operator *(SensorReading reading, double factor) =>
        new(reading.Value * factor, reading.Unit, reading.CapturedAt, reading.SampleCount);

    public static SensorReading operator /(SensorReading reading, double divisor)
    {
        if (divisor == 0d) throw new DivideByZeroException("Cannot scale a sensor reading by zero.");
        return new SensorReading(reading.Value / divisor, reading.Unit, reading.CapturedAt, reading.SampleCount);
    }

    public static bool operator >(SensorReading left, SensorReading right)
    {
        GuardCompatible(left, right, ">");
        return left.Value > right.Value;
    }

    public static bool operator <(SensorReading left, SensorReading right)
    {
        GuardCompatible(left, right, "<");
        return left.Value < right.Value;
    }

    // Ordering compares magnitude, through the same unit-checked CompareTo as sorting does, so
    // two readings of equal value satisfy both >= and <= whatever time they were taken.
    // Equality (==) is identity — same value, unit and moment — because two different readings
    // that happen to match are still two readings.
    public static bool operator >=(SensorReading left, SensorReading right) => left.CompareTo(right) >= 0;

    public static bool operator <=(SensorReading left, SensorReading right) => left.CompareTo(right) <= 0;

    public static bool operator ==(SensorReading left, SensorReading right) => left.Equals(right);

    public static bool operator !=(SensorReading left, SensorReading right) => !left.Equals(right);

    /// <summary>Calibration offset, e.g. <c>probe + 1.5</c> to correct a sensor that reads low.</summary>
    public static SensorReading operator +(SensorReading reading, double offset) =>
        new(reading.Value + offset, reading.Unit, reading.CapturedAt, reading.SampleCount);

    /// <summary>Envelope checks read as they would be written: <c>if (reading &gt; 65d)</c>.</summary>
    public static bool operator >(SensorReading reading, double threshold) => reading.Value > threshold;

    public static bool operator <(SensorReading reading, double threshold) => reading.Value < threshold;

    public static explicit operator double(SensorReading reading) => reading.Value;

    /// <summary>
    /// Folds any number of compatible readings into one through the overloaded <c>+</c>, so a
    /// whole bank of meters aggregates with the same unit check as a pair. The span keeps it
    /// allocation-free over an array or a slice of one.
    /// </summary>
    public static SensorReading Sum(ReadOnlySpan<SensorReading> readings)
    {
        if (readings.IsEmpty) throw new ArgumentException("Nothing to sum.", nameof(readings));

        var total = readings[0];
        for (var i = 1; i < readings.Length; i++) total += readings[i];
        return total;
    }

    public int CompareTo(SensorReading other)
    {
        GuardCompatible(this, other, "CompareTo");
        return Value.CompareTo(other.Value);
    }

    public bool Equals(SensorReading other) =>
        Value.Equals(other.Value) &&
        string.Equals(Unit, other.Unit, StringComparison.OrdinalIgnoreCase) &&
        CapturedAt.Equals(other.CapturedAt);

    public override bool Equals(object? obj) => obj is SensorReading other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(Value, Unit.ToLowerInvariant(), CapturedAt);

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Value:0.###} {Unit}");

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static void GuardCompatible(in SensorReading left, in SensorReading right, string op)
    {
        if (!string.Equals(left.Unit, right.Unit, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Cannot apply '{op}' to readings measured in '{left.Unit}' and '{right.Unit}'.");
        }
    }
}
