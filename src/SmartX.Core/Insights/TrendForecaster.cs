using SmartX.Core.Telemetry;

namespace SmartX.Core.Insights;

/// <summary>Where a node's readings are heading, and when they will leave the envelope if they keep going.</summary>
public sealed record TrendForecast(double SlopePerSecond, double? SecondsToBreach, bool HeadingUp);

/// <summary>
/// Projects a node's recent readings forward to warn before it breaches its envelope.
/// </summary>
/// <remarks>
/// An ordinary least-squares line through the last readings gives the rate of change. If the
/// line is heading towards a bound, solving it for that bound gives the time left. This is
/// what turns "the node is critical" into "the node will be critical in about 40 seconds",
/// which is the point at which someone can still do something about it.
/// </remarks>
public static class TrendForecaster
{
    /// <summary>The least R² a fitted line needs before its projection is trusted.</summary>
    public const double MinFit = 0.6;

    /// <param name="newestFirst">Recent readings, newest first, as the scoring window returns them.</param>
    public static TrendForecast? Forecast(IReadOnlyList<SensorReading> newestFirst, double min, double max, int minPoints = 8)
    {
        if (newestFirst.Count < minPoints) return null;

        var origin = newestFirst[^1].CapturedAt;
        double n = newestFirst.Count, sumX = 0, sumY = 0, sumXY = 0, sumXX = 0;

        foreach (var reading in newestFirst)
        {
            var x = (reading.CapturedAt - origin).TotalSeconds;
            var y = reading.Value;
            sumX += x;
            sumY += y;
            sumXY += x * y;
            sumXX += x * x;
        }

        var denominator = n * sumXX - sumX * sumX;
        if (Math.Abs(denominator) < 1e-9) return null;

        var slope = (n * sumXY - sumX * sumY) / denominator;
        var intercept = (sumY - slope * sumX) / n;

        // Only a real trend counts. Noise around a flat mean always fits some line; R² says how
        // much of the movement the line explains, and below MinFit it is mostly noise.
        var mean = sumY / n;
        double residual = 0, total = 0;
        foreach (var reading in newestFirst)
        {
            var x = (reading.CapturedAt - origin).TotalSeconds;
            var predicted = intercept + slope * x;
            residual += (reading.Value - predicted) * (reading.Value - predicted);
            total += (reading.Value - mean) * (reading.Value - mean);
        }

        var rSquared = total < 1e-12 ? 0d : 1d - residual / total;
        if (rSquared < MinFit) return new TrendForecast(slope, null, slope > 0);

        var nowX = (newestFirst[0].CapturedAt - origin).TotalSeconds;
        var fitted = intercept + slope * nowX;

        // Already outside, or flat: nothing to forecast.
        if (fitted < min || fitted > max || Math.Abs(slope) < 1e-9)
        {
            return new TrendForecast(slope, null, slope > 0);
        }

        var bound = slope > 0 ? max : min;
        var seconds = (bound - fitted) / slope;

        return new TrendForecast(slope, seconds > 0 ? seconds : null, slope > 0);
    }
}
