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
        AgentsTab = Page(Localization.LocalizeString("Agents", 478), model.Agents is { } agents ? new AgentsPage(agents) : AdminNotice.View(AdminNotice.AIOff));
        PermissionsTab = Page(Localization.LocalizeString("Permissions", 479), model.Permissions is { } permissions ? new PermissionsPage(permissions) : AdminNotice.View(AdminNotice.AIOff));
        ConnectionsTab = Page(Localization.LocalizeString("Connections", 480), model.Connections is { } connections ? new ConnectionsPage(connections) : AdminNotice.View(AdminNotice.MCPOff));
        UsageTab = Page(Localization.LocalizeString("Usage", 481), model.Usage is { } usage ? new UsagePage(usage) : AdminNotice.View(AdminNotice.AIOff));
        Tabs = new TabControl
        {
            Pages = { AgentsTab, PermissionsTab, ConnectionsTab, UsageTab },
        };
        Tabs.SelectedPage = model.Agents is null ? ConnectionsTab : AgentsTab;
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
