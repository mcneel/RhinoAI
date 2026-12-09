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
        Tabs = new TabControl
        {
            Pages =
            {
                AgentsTab,
                Page(Localization.LocalizeString("Permissions", 479), new PermissionsPage(model.Permissions)),
                Page(Localization.LocalizeString("Connections", 480), new ConnectionsPage(model.Connections)),
                Page(Localization.LocalizeString("Usage", 481), new UsagePage(model.Usage)),
            },
        };
        Tabs.SelectedPage = AgentsTab;
        Content = Tabs;
    }

    private SettingsViewModel Model { get; }

    private TabControl Tabs { get; }

    private TabPage AgentsTab { get; }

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
