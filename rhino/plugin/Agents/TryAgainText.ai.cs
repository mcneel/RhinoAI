using Rhino.UI;

namespace Rhino.AI;

internal static class TryAgainText
{
    public static string RateLimited(string vendor, TimeSpan retryAfter)
        => string.Format(Localization.LocalizeString("{0} rate limited the request.", 20), vendor) + " " + Wait(retryAfter);

    public static string Overloaded(string vendor, TimeSpan? retryAfter)
        => string.Format(Localization.LocalizeString("{0} is temporarily overloaded.", 21), vendor) + " "
            + (retryAfter is TimeSpan delay ? Wait(delay) : Localization.LocalizeString("Try again in a moment.", 22));

    private static string Wait(TimeSpan retryAfter)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        return seconds switch
        {
            1 => Localization.LocalizeString("Try again in 1 second.", 23),
            < 60 => string.Format(Localization.LocalizeString("Try again in {0} seconds.", 24), seconds),
            _ => string.Format(Localization.LocalizeString("Try again at {0}.", 25), UsageLimitText.ResetTime(DateTimeOffset.Now.AddSeconds(seconds))),
        };
    }
}
