using System.Globalization;

namespace SmartX.Core.Streaming;

/// <summary>
/// The operators' clock. The facilities are in South Africa, so "14:00 to 16:00" means South
/// African Standard Time (UTC+2, no daylight saving). Readings are stored in UTC; this is where
/// an operator's wall-clock time is turned into an instant.
/// </summary>
public static class OperatorTime
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(2);

    /// <summary>
    /// Parses an ISO-8601 time. One with an offset or a trailing Z is taken as written; one
    /// without (what a browser's datetime-local input sends) is read as operator time.
    /// </summary>
    public static bool TryParse(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return false;
        }

        value = parsed.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(parsed, TimeSpan.Zero),
            DateTimeKind.Local => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture),
            _ => new DateTimeOffset(parsed, Offset)
        };
        return true;
    }

    /// <summary>An instant shown on the operators' clock.</summary>
    public static DateTimeOffset ToOperator(DateTimeOffset value) => value.ToOffset(Offset);
}
