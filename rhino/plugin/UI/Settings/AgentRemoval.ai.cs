using Eto.Forms;

using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal static class AgentRemoval
{
    public static void Confirm(Control parent, AgentsPageViewModel page, AgentItemViewModel agent)
    {
        DialogResult answer = Eto.Forms.MessageBox.Show(
            parent,
            agent.RemoveNote,
            string.Format(Localization.LocalizeString("Remove {0}?", 318), agent.DisplayName),
            MessageBoxButtons.YesNo,
            MessageBoxType.Question,
            MessageBoxDefaultButton.No);

        if (answer == DialogResult.Yes)
            page.Remove(agent);
    }
}
