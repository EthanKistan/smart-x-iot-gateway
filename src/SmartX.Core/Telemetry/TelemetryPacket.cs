using System.Globalization;
using System.Numerics;

namespace SmartX.Core.Telemetry;

/// <summary>Quality flag stamped on a packet by the ingestion pipeline.</summary>
public enum TelemetryQuality
{
    Good = 0,
    Suspect = 1,
    Stale = 2,
    Rejected = 3
}

/// <summary>
/// Lets the gateway hold float, int and bool packets in one collection. The payload itself
/// is deliberately not on this interface — exposing it as object is what would cause boxing.
/// </summary>
public interface ITelemetryPacket
{
    string DeviceId { get; }
    string Metric { get; }
    string Unit { get; }
    DateTimeOffset CapturedAt { get; }
    TelemetryQuality Quality { get; }
    string PayloadTypeName { get; }
    string FormatPayload();
}

/// <summary>
/// Envelope carrying one strongly typed sensor payload.
/// </summary>
/// <remarks>
/// T is constrained to struct and held in a field of type T, so the JIT specialises this over
/// each value type and a TelemetryPacket&lt;float&gt; stores a real float inline. An
/// <c>object Payload</c> would instead box every reading, thousands per second.
/// </remarks>
public sealed class TelemetryPacket<T> : ITelemetryPacket where T : struct
{
    public TelemetryPacket(
        string deviceId,
        string metric,
        T payload,
        string unit,
        DateTimeOffset capturedAt,
        TelemetryQuality quality = TelemetryQuality.Good)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(metric);

        DeviceId = deviceId;
        Metric = metric;
        Payload = payload;
        Unit = unit ?? string.Empty;
        CapturedAt = capturedAt;
        Quality = quality;
    }

    public string DeviceId { get; }
    public string Metric { get; }

    public T Payload { get; }

    public string Unit { get; }
    public DateTimeOffset CapturedAt { get; }
    public TelemetryQuality Quality { get; }

    public string PayloadTypeName => typeof(T).Name;

    public TelemetryPacket<T> WithQuality(TelemetryQuality quality) =>
        new(DeviceId, Metric, Payload, Unit, CapturedAt, quality);

    public string FormatPayload()
    {
        // typeof(T) is a JIT-time constant for a value type, so each instantiation compiles to
        // exactly one of these branches, and the (X)(object) cast inside it is recognised and
        // removed rather than boxing. Casting to IFormattable instead would box every call.
        if (typeof(T) == typeof(float)) return ((float)(object)Payload).ToString("0.###", CultureInfo.InvariantCulture);
        if (typeof(T) == typeof(double)) return ((double)(object)Payload).ToString("0.###", CultureInfo.InvariantCulture);
        if (typeof(T) == typeof(int)) return ((int)(object)Payload).ToString(CultureInfo.InvariantCulture);
        if (typeof(T) == typeof(long)) return ((long)(object)Payload).ToString(CultureInfo.InvariantCulture);
        if (typeof(T) == typeof(bool)) return (bool)(object)Payload ? "true" : "false";

        // Anything else: a constrained call on the value type, which does not box either.
        return Payload.ToString() ?? string.Empty;
    }

    public override string ToString() =>
        $"{DeviceId}/{Metric} = {FormatPayload()}{(string.IsNullOrEmpty(Unit) ? "" : " " + Unit)}";
}

public static class TelemetryPacket
{
    /// <summary>Type-inferring factory, so call sites don't repeat the payload type.</summary>
    public static TelemetryPacket<T> Create<T>(
        string deviceId,
        string metric,
        T payload,
        string unit,
        DateTimeOffset? capturedAt = null,
        TelemetryQuality quality = TelemetryQuality.Good) where T : struct =>
        new(deviceId, metric, payload, unit, capturedAt ?? DateTimeOffset.UtcNow, quality);

    /// <summary>
    /// Adds two numeric packets through generic math, so the same method covers int wattage
    /// and float moisture without boxing.
    /// </summary>
    public static TelemetryPacket<T> Aggregate<T>(TelemetryPacket<T> left, TelemetryPacket<T> right)
        where T : struct, INumber<T>
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (!string.Equals(left.Metric, right.Metric, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Refusing to aggregate unrelated metrics '{left.Metric}' and '{right.Metric}'.");
        }

        var worstQuality = (TelemetryQuality)Math.Max((int)left.Quality, (int)right.Quality);

        return new TelemetryPacket<T>(
            $"{left.DeviceId}+{right.DeviceId}",
            left.Metric,
            left.Payload + right.Payload,
            left.Unit,
            left.CapturedAt > right.CapturedAt ? left.CapturedAt : right.CapturedAt,
            worstQuality);
    }

    public static TelemetryPacket<T> Delta<T>(TelemetryPacket<T> current, TelemetryPacket<T> previous)
        where T : struct, INumber<T>
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(previous);

        return new TelemetryPacket<T>(
            current.DeviceId,
            $"{current.Metric}_delta",
            current.Payload - previous.Payload,
            current.Unit,
            current.CapturedAt,
            current.Quality);
    }
}
