using Rhino.UI;

namespace Rhino.AI.UI;

internal static class ModelLabels
{
    // Display names come from Definitions.json, which the string extractor cannot read.
    public static string Localize(string display) => display
        .Replace("(latest)", Localization.LocalizeString("(latest)", 219))
        .Replace("(1M context)", Localization.LocalizeString("(1M context)", 220));
}
