using Rhino.UI;

namespace Rhino.AI;

internal static class TryAgainText
{
    public static string RateLimited(string vendor, TimeSpan retryAfter)
        => string.Format(LOC.STR("{0} rate limited the request."), vendor) + " " + Wait(retryAfter);

    public static string Overloaded(string vendor, TimeSpan? retryAfter)
        => string.Format(LOC.STR("{0} is temporarily overloaded."), vendor) + " "
            + (retryAfter is TimeSpan delay ? Wait(delay) : LOC.STR("Try again in a moment."));

    private static string Wait(TimeSpan retryAfter)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        return seconds switch
        {
            1 => LOC.STR("Try again in 1 second."),
            < 60 => string.Format(LOC.STR("Try again in {0} seconds."), seconds),
            _ => string.Format(LOC.STR("Try again at {0}."), UsageLimitText.ResetTime(DateTimeOffset.Now.AddSeconds(seconds))),
        };
    }
}
