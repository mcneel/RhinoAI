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
        Content = Tabs;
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
