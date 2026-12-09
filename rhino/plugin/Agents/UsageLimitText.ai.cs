using System.Globalization;

using Rhino.UI;

namespace Rhino.AI;

internal static class UsageLimitText
{
    public static string Step(RateLimitTurn limit, int used)
        => WithReset(string.Format(Localization.LocalizeString("{0}% of your {1} used.", 31), used, LimitName(limit)), limit);

    public static string Reached(RateLimitTurn limit)
        => WithReset(string.Format(Localization.LocalizeString("You've reached your {0}.", 32), LimitName(limit)), limit);

    public static string Heading(RateLimitTurn limit)
    {
        if (limit.Window == TimeSpan.FromHours(5)) return Localization.LocalizeString("5-hour limit", 33);
        if (limit.Window != TimeSpan.FromDays(7)) return Localization.LocalizeString("Usage limit", 34);

        return limit.Scope is string scope ? string.Format(Localization.LocalizeString("Weekly {0} limit", 35), scope) : Localization.LocalizeString("Weekly limit", 36);
    }

    private static string WithReset(string text, RateLimitTurn limit)
        => limit.ResetsAt is DateTimeOffset resetsAt
            ? text + " " + string.Format(Localization.LocalizeString("Resets {0}.", 37), ResetTime(resetsAt))
            : text;

    public static string ResetTime(DateTimeOffset resetsAt)
    {
        DateTimeOffset local = resetsAt.ToLocalTime();
        string format = local - DateTimeOffset.Now < TimeSpan.FromDays(1) ? "t" : "g";
        return local.ToString(format, CultureInfo.CurrentCulture);
    }

    private static string LimitName(RateLimitTurn limit)
    {
        if (limit.Window == TimeSpan.FromHours(5)) return Localization.LocalizeString("5-hour limit", 38);
        if (limit.Window != TimeSpan.FromDays(7)) return Localization.LocalizeString("usage limit", 39);

        return limit.Scope is string scope ? string.Format(Localization.LocalizeString("weekly {0} limit", 40), scope) : Localization.LocalizeString("weekly limit", 41);
    }
}
