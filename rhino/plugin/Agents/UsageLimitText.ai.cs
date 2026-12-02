using System.Globalization;

using Rhino.UI;

namespace Rhino.AI;

internal static class UsageLimitText
{
    public static string Step(RateLimitTurn limit, int used)
        => WithReset(string.Format(LOC.STR("{0}% of your {1} used."), used, LimitName(limit)), limit);

    public static string Reached(RateLimitTurn limit)
        => WithReset(string.Format(LOC.STR("You've reached your {0}."), LimitName(limit)), limit);

    public static string Heading(RateLimitTurn limit)
    {
        if (limit.Window == TimeSpan.FromHours(5)) return LOC.STR("5-hour limit");
        if (limit.Window != TimeSpan.FromDays(7)) return LOC.STR("Usage limit");

        return limit.Scope is string scope ? string.Format(LOC.STR("Weekly {0} limit"), scope) : LOC.STR("Weekly limit");
    }

    private static string WithReset(string text, RateLimitTurn limit)
        => limit.ResetsAt is DateTimeOffset resetsAt
            ? text + " " + string.Format(LOC.STR("Resets {0}."), ResetTime(resetsAt))
            : text;

    private static string ResetTime(DateTimeOffset resetsAt)
    {
        DateTimeOffset local = resetsAt.ToLocalTime();
        string format = local - DateTimeOffset.Now < TimeSpan.FromDays(1) ? "t" : "g";
        return local.ToString(format, CultureInfo.CurrentCulture);
    }

    private static string LimitName(RateLimitTurn limit)
    {
        if (limit.Window == TimeSpan.FromHours(5)) return LOC.STR("5-hour limit");
        if (limit.Window != TimeSpan.FromDays(7)) return LOC.STR("usage limit");

        return limit.Scope is string scope ? string.Format(LOC.STR("weekly {0} limit"), scope) : LOC.STR("weekly limit");
    }
}
