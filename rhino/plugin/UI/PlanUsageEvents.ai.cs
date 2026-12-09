using System.Globalization;

using Rhino.UI;

namespace Rhino.AI.UI;

internal static class PlanUsageEvents
{
    public static UsageEvent From(string agentName, UsageReading reading) => reading switch
    {
        UsageReading.Read { Limits.Count: > 0 } read => new UsageEvent(agentName, [.. read.Limits.Select(Limit)], Note: null),
        UsageReading.NoPlan => Note(agentName, string.Format(Localization.LocalizeString("{0} has no plan usage limits.", 281), agentName)),
        
        _ => Note(agentName, string.Format(Localization.LocalizeString("{0} did not report any plan usage.", 282), agentName)),
    };

    public static UsageEvent Offline() => Note(null, Localization.LocalizeString("Internet access is disabled.", 283));

    public static UsageEvent NoAgent() => Note(null, Localization.LocalizeString("No AI agent available. Open settings to configure one.", 8));

    private static UsageEvent Note(string? agentName, string note) => new(agentName, [], note);

    private static PanelUsageLimit Limit(RateLimitTurn limit) => new(
        UsageLimitText.Heading(limit),
        limit.UsedPercent,
        limit.LimitReached,
        limit.ResetsAt?.ToString("O", CultureInfo.InvariantCulture));
}
