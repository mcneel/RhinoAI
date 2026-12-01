using System.Globalization;

using Rhino.UI;

namespace Rhino.AI.UI;

internal static class PlanUsageEvents
{
    public static UsageEvent From(string agentName, UsageReading reading) => reading switch
    {
        UsageReading.Read { Limits.Count: > 0 } read => new UsageEvent(agentName, [.. read.Limits.Select(Limit)], Note: null),
        UsageReading.Read => Note(agentName, string.Format(LOC.STR("{0} did not report any plan usage. Plan usage is only reported when signed in with a subscription."), agentName)),
        UsageReading.CliNotFound => Note(agentName, string.Format(LOC.STR("Could not find the {0} CLI."), agentName)),
        UsageReading.NoPlan => Note(agentName, string.Format(LOC.STR("{0} has no plan usage limits. API keys are billed by the token."), agentName)),
        _ => throw new ArgumentOutOfRangeException(nameof(reading)),
    };

    public static UsageEvent Offline() => Note(null, LOC.STR("Internet access is off in Rhino, so agents cannot connect."));

    public static UsageEvent NoAgent() => Note(null, Localization.LocalizeString("No AI agent available. Open AI settings to configure one.", 8));

    private static UsageEvent Note(string? agentName, string note) => new(agentName, [], note);

    private static PanelUsageLimit Limit(RateLimitTurn limit) => new(
        UsageLimitText.Heading(limit),
        limit.UsedPercent,
        limit.LimitReached,
        limit.ResetsAt?.ToString("O", CultureInfo.InvariantCulture));
}
