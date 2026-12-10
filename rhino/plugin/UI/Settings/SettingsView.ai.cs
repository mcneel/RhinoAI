using Eto.Drawing;
using Eto.Forms;

using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal sealed class SettingsView : Panel
{
    private const int PagePadding = 8;

    public SettingsView(SettingsViewModel model)
    {
        Model = model;
        DataContext = model;
        AgentsTab = Page(Localization.LocalizeString("Agents", 478), new AgentsPage(model.Agents));
        PermissionsTab = Page(Localization.LocalizeString("Permissions", 479), new PermissionsPage(model.Permissions));
        ConnectionsTab = Page(Localization.LocalizeString("Connections", 480), new ConnectionsPage(model.Connections));
        UsageTab = Page(Localization.LocalizeString("Usage", 481), new UsagePage(model.Usage));
        Tabs = new TabControl
        {
            Pages = { AgentsTab, PermissionsTab, ConnectionsTab, UsageTab },
        };
        Tabs.SelectedPage = AgentsTab;

        // RH-100462: with DISABLE_RHINO_AI_TOOLS the Agents, Permissions and Usage tabs configure only the AI
        // tools, so they stay visible but read-only. The Connections tab is the MCP server's, and its page
        // disables what DISABLE_RHINO_MCP turns off; loading AI-created commands stays available.
        if (!AIPolicy.AreAIToolsAllowed)
        {
            foreach (TabPage page in new[] { AgentsTab, PermissionsTab, UsageTab })
            {
                if (page.Content is Control content)
                    content.Enabled = false;
            }
            Tabs.SelectedPage = ConnectionsTab;
        }

        // RH-100462: a notice above the tabs names each administrator switch that is on.
        Content = PolicyNotice() is Control notice
            ? new TableLayout
            {
                Spacing = new Size(0, 10),
                Rows = { new TableRow(notice), new TableRow(Tabs) { ScaleHeight = true } },
            }
            : Tabs;
    }

    // RH-100462: one line per administrator switch that is on, or null when neither is.
    private static Control? PolicyNotice()
    {
        List<string> lines = [];
        if (!AIPolicy.AreAIToolsAllowed)
            lines.Add(AIPolicy.AIToolsDisabledNotice);
        if (!AIPolicy.IsMcpAllowed)
            lines.Add(AIPolicy.McpDisabledNotice);
        if (lines.Count == 0)
            return null;
        return new Label { Text = string.Join(Environment.NewLine, lines), Wrap = WrapMode.Word, Font = SystemFonts.Bold() };
    }

    private SettingsViewModel Model { get; }

    private TabControl Tabs { get; }

    private TabPage AgentsTab { get; }

    private TabPage PermissionsTab { get; }

    private TabPage ConnectionsTab { get; }

    private TabPage UsageTab { get; }

    public void Select(SettingsTab tab) => Tabs.SelectedPage = tab switch
    {
        SettingsTab.Agents => AgentsTab,
        SettingsTab.Permissions => PermissionsTab,
        SettingsTab.Connections => ConnectionsTab,
        SettingsTab.Usage => UsageTab,
        _ => throw new ArgumentOutOfRangeException(nameof(tab), tab, null),
    };

    public bool TryCommit()
    {
        if (Model.TryCommit())
            return true;

        Tabs.SelectedPage = AgentsTab;
        return false;
    }

    private static TabPage Page(string title, Control content) => new()
    {
        Text = title,
        Padding = new Padding(PagePadding),
        Content = content,
    };
}
