using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal static class EffortLabels
{
    // Effort ids come from Definitions.json and are sent as-is, so only the label is localized.
    public static string Localize(string effort) => effort.ToLowerInvariant() switch
    {
        AgentDefinition.DefaultEffort => Localization.LocalizeString("Default", 367),
        "none" => Localization.LocalizeString("None", 368),
        "minimal" => Localization.LocalizeString("Minimal", 369),
        "low" => Localization.LocalizeString("Low", 370),
        "medium" => Localization.LocalizeString("Medium", 371),
        "high" => Localization.LocalizeString("High", 372),
        "xhigh" => Localization.LocalizeString("Extra high", 373),
        "max" => Localization.LocalizeString("Max", 374),
        "ultra" => Localization.LocalizeString("Ultra", 375),
        "light" => Localization.LocalizeString("Light", 376),
        "moderate" => Localization.LocalizeString("Moderate", 377),
        "deep" => Localization.LocalizeString("Deep", 378),
        _ => effort,
    };
}
