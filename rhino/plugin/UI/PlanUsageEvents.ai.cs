using System.Globalization;

using Rhino.UI;

namespace Rhino.AI.UI;

internal static class PlanUsageEvents
{
    public static UsageEvent From(string agentName, UsageReading reading) => reading switch
    {
        UsageReading.Read { Limits.Count: > 0 } read => new UsageEvent(agentName, [.. read.Limits.Select(Limit)], Note: null),
        UsageReading.NoPlan => Note(agentName, string.Format(LOC.STR("{0} has no plan usage limits."), agentName)),
        
        _ => Note(agentName, string.Format(LOC.STR("{0} did not report any plan usage."), agentName)),
    };

    public static UsageEvent Offline() => Note(null, LOC.STR("Internet access is disabled."));

    public static UsageEvent NoAgent() => Note(null, Localization.LocalizeString("No AI agent available. Open settings to configure one.", 8));

    private static UsageEvent Note(string? agentName, string note) => new(agentName, [], note);

    private static PanelUsageLimit Limit(RateLimitTurn limit) => new(
        UsageLimitText.Heading(limit),
        limit.UsedPercent,
        limit.LimitReached,
        limit.ResetsAt?.ToString("O", CultureInfo.InvariantCulture));
}
