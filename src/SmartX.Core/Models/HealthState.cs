namespace SmartX.Core.Models;

/// <summary>
/// Ordered severity ladder. The ordering is load-bearing: the pulse grid sorts by
/// <c>(int)</c> value to decide which nodes surface in the triage feed first.
/// </summary>
public enum HealthState
{
    Nominal = 0,
    Drifting = 1,
    Anomalous = 2,
    Critical = 3,
    Offline = 4
}
