using Eto.Drawing;

using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal enum StatusTone { Ok, Warn, Neutral }

internal enum AgentStatusKind { Ready, NotFound, NeedsKey, NeedsUrl, NeedsModel, Disabled, Offline }

internal sealed record AgentStatus(AgentStatusKind Kind, string? Why);

internal static class AgentStatuses
{
    public static StatusTone Tone(AgentStatusKind kind) => kind switch
    {
        AgentStatusKind.Ready => StatusTone.Ok,
        AgentStatusKind.Disabled => StatusTone.Neutral,
        AgentStatusKind.NotFound or AgentStatusKind.NeedsKey or AgentStatusKind.NeedsUrl or AgentStatusKind.NeedsModel or AgentStatusKind.Offline => StatusTone.Warn,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static string Label(AgentStatusKind kind) => kind switch
    {
        AgentStatusKind.Ready => Localization.LocalizeString("Ready", 340),
        AgentStatusKind.NotFound => Localization.LocalizeString("Not found", 341),
        AgentStatusKind.NeedsKey => Localization.LocalizeString("Needs a key", 342),
        AgentStatusKind.NeedsUrl => Localization.LocalizeString("Needs a URL", 343),
        AgentStatusKind.NeedsModel => Localization.LocalizeString("Needs a model", 344),
        AgentStatusKind.Disabled => Localization.LocalizeString("Disabled", 345),
        AgentStatusKind.Offline => Localization.LocalizeString("Offline", 346),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static Color Colour(StatusTone tone) => tone switch
    {
        StatusTone.Ok => Palette.Allow,
        StatusTone.Warn => Palette.Warning,
        StatusTone.Neutral => Palette.SeriesOther,
        _ => throw new ArgumentOutOfRangeException(nameof(tone), tone, null),
    };
}
