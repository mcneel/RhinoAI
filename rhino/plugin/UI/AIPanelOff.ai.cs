using System.Runtime.InteropServices;

using Eto.Forms;

namespace Rhino.AI.UI;

// Registered in AIPanel's place when the AI tools are off. It shares AIPanel's id, so saved layouts still find it, and it starts no web view or listener.
[Guid(AIPanel.PanelGuid)]
public sealed class AIPanelOff : Panel
{
    public AIPanelOff()
    {
        Padding = 12;
        Content = AdminNotice.View(AdminNotice.AIOff);
    }
}
