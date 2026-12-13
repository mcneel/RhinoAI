using Eto.Drawing;
using Eto.Forms;

using Rhino.UI;

namespace Rhino.AI.UI;

// RH-100462: the AI wording matches Rhino.UI and Grasshopper 2, so one switch reads the same everywhere.
internal static class AdminNotice
{
    public static string AIOff => Localization.LocalizeString("Rhino's AI tools are turned off by your administrator (DISABLE_RHINO_AI_TOOLS).", 221);

    public static string MCPOff => Localization.LocalizeString("Rhino's MCP server is turned off by your administrator (DISABLE_RHINO_MCP).", 222);

    public static Control View(string text) => new Label
    {
        Text = text,
        Wrap = WrapMode.Word,
        TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextColor = SystemColors.DisabledText,
    };
}
