using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal static class EffortLabels
{
    // Effort ids come from Definitions.json and are sent as-is, so only the label is localized.
    public static string Localize(string effort) => effort.ToLowerInvariant() switch
    {
        AgentDefinition.DefaultEffort => LOC.STR("Default"),
        "none" => LOC.STR("None"),
        "minimal" => LOC.STR("Minimal"),
        "low" => LOC.STR("Low"),
        "medium" => LOC.STR("Medium"),
        "high" => LOC.STR("High"),
        "xhigh" => LOC.STR("Extra high"),
        "max" => LOC.STR("Max"),
        "ultra" => LOC.STR("Ultra"),
        "light" => LOC.STR("Light"),
        "moderate" => LOC.STR("Moderate"),
        "deep" => LOC.STR("Deep"),
        _ => effort,
    };
}
