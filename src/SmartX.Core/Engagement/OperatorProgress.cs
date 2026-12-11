namespace SmartX.Core.Engagement;

/// <summary>
/// The operator's side of the engagement strategy. Node scores reward a healthy mesh; these
/// reward the person for coming back and closing the loop on what they find. Points are
/// weighted towards resolving, so the cheapest action (reporting) is never the best one.
/// </summary>
public static class OperatorProgress
{
    public const int PointsForDailyVisit = 5;
    public const int PointsForReport = 10;
    public const int PointsForAcknowledge = 5;
    public const int PointsForResolve = 20;

    /// <summary>A visit within this long of the previous one is the same shift, not a new visit.</summary>
    public static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(30);

    private static readonly (int Threshold, string Title)[] Ranks =
    [
        (0, "Observer"),
        (50, "Technician"),
        (150, "Field Engineer"),
        (400, "Senior Engineer"),
        (1000, "Mesh Warden")
    ];

    public static string RankFor(int points)
    {
        var title = Ranks[0].Title;
        foreach (var (threshold, name) in Ranks)
        {
            if (points >= threshold) title = name;
        }
        return title;
    }

    /// <summary>Points at which the operator's current rank starts.</summary>
    public static int RankThreshold(int points)
    {
        var floor = Ranks[0].Threshold;
        foreach (var (threshold, _) in Ranks)
        {
            if (points >= threshold) floor = threshold;
        }
        return floor;
    }

    /// <summary>The next rank up and how many points it takes, or null at the top.</summary>
    public static (string Title, int PointsNeeded, int Threshold)? NextRank(int points)
    {
        foreach (var (threshold, name) in Ranks)
        {
            if (points < threshold) return (name, threshold - points, threshold);
        }
        return null;
    }

    /// <summary>
    /// Advances a daily visit streak. Visiting again on the same day changes nothing, the next
    /// calendar day extends it, and any longer gap starts it again at one.
    /// </summary>
    public static int NextVisitStreak(DateOnly? lastVisitDay, DateOnly today, int currentStreak)
    {
        if (lastVisitDay is null) return 1;
        if (lastVisitDay.Value == today) return Math.Max(1, currentStreak);
        if (lastVisitDay.Value.AddDays(1) == today) return currentStreak + 1;
        return 1;
    }
}
