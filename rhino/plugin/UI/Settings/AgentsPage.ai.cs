using System.Collections.Specialized;

using Eto.Drawing;
using Eto.Forms;

using Rhino.UI;

using Rhino.AI.UI.Settings;

namespace Rhino.AI.UI.Settings;

internal sealed class AgentsPage : Panel
{
    private const int ListWidth = 250;
    private const int RowHeight = 44;
    private const int StarWidth = 30;
    private const int Gap = 12;
    private const int MinListWidth = 170;
    private const int MinDetailWidth = 340;
    private const int StackedRows = 4;
    private const int MinStackedRows = 2;
    private const int MinDetailHeight = 260;

    private bool isSyncing;
    private bool isStacked;
    private AgentItemViewModel? fresh;

    public AgentsPage(AgentsPageViewModel model)
    {
        Model = model;
        DataContext = model;
        List = AgentList();
        Detail = new Panel();
        Adding = AddMenu();

        Button add = new() { Text = Localization.LocalizeString("Add Agent…", 319) };
        add.Click += (_, _) => Adding.Show(add, new PointF(0, add.Height));
        Button reset = new() { Text = Localization.LocalizeString("Reset", 320) };
        reset.Click += (_, _) => ConfirmReset();

        Left = new TableLayout
        {
            Spacing = new Size(0, 8),
            Rows =
            {
                new TableRow(List) { ScaleHeight = true },
                new TableRow(new TableLayout { Spacing = new Size(6, 0), Rows = { new TableRow(add, reset, null) } }),
            },
        };

        Split = new Scrollable { Border = BorderType.None, ExpandContentWidth = true, ExpandContentHeight = true };
        Split.SizeChanged += (_, _) => Arrange();
        Arrange();

        Content = new TableLayout
        {
            Rows =
            {
                new TableRow(Banner(Note(Localization.LocalizeString("Internet access is disabled.", 321), Palette.Warning), model.IsOffline)),
                new TableRow(PageProblem()),
                new TableRow(Split) { ScaleHeight = true },
            },
        };

        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentsPageViewModel.Selected))
                ShowSelected();
        };
        model.Agents.CollectionChanged += (_, e) => Track(e);
        List.SelectionChanged += (_, _) =>
        {
            if (!isSyncing && List.SelectedItem is AgentItemViewModel agent)
                model.Selected = agent;
        };
        List.LoadComplete += (_, _) => ShowSelected();
        ShowSelected();
    }

    private AgentsPageViewModel Model { get; }

    private GridView List { get; }

    private Panel Detail { get; }

    private ContextMenu Adding { get; }

    private Dictionary<AgentItemViewModel, AgentDetailView> Details { get; } = [];

    private TableLayout Left { get; }

    // A Panel grows to its content's natural width on WPF, which fed back into the layout choice; a Scrollable follows the page.
    private Scrollable Split { get; }

    private void Arrange()
    {
        int width = Split.Width;
        bool stack = width > 0 && width < MinListWidth + Gap + MinDetailWidth;
        Left.Width = stack ? width : width <= 0 ? ListWidth : Math.Max(MinListWidth, Math.Min(ListWidth, width - Gap - MinDetailWidth));
        if (stack)
        {
            int rows = Math.Max(MinStackedRows, Math.Min(StackedRows, (Split.Height - MinDetailHeight) / RowHeight));
            List.Height = rows * RowHeight + 2;
            int left = (int)Math.Ceiling(Left.GetPreferredSize(new SizeF(width, float.PositiveInfinity)).Height);
            Detail.Height = Math.Max(0, Split.Height - left - Gap);
        }
        else
        {
            List.Height = -1;
            Detail.Height = -1;
        }

        if (isStacked == stack && Split.Content is not null)
            return;

        isStacked = stack;
        Left.Detach();
        Detail.Detach();
        Split.Content = stack
            ? new TableLayout
            {
                Spacing = new Size(0, Gap),
                Rows = { new TableRow(Left), new TableRow(Detail), new TableRow { ScaleHeight = true } },
            }
            : new TableLayout
            {
                Spacing = new Size(Gap, 0),
                Rows = { new TableRow(new TableCell(Left), new TableCell(Detail, true)) },
            };
    }

    private void ShowSelected()
    {
        AgentItemViewModel? agent = Model.Selected;
        int row = agent is null ? -1 : Model.Agents.IndexOf(agent);
        if (List.SelectedRow != row)
        {
            isSyncing = true;
            List.SelectedRow = row;
            isSyncing = false;
        }

        if (row >= 0)
            List.ScrollToRow(row);

        if (agent is null)
        {
            Detail.Content = new Label
            {
                Text = Model.IsEmpty ? Localization.LocalizeString("No agents.", 322) : string.Empty,
                TextColor = Palette.Secondary,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            return;
        }

        if (!Details.TryGetValue(agent, out AgentDetailView? view))
            Details[agent] = view = new AgentDetailView(Model, agent);
        Detail.Content = view;

        if (ReferenceEquals(agent, fresh))
        {
            fresh = null;
            Application.Instance.AsyncInvoke(view.FocusName);
        }
    }

    private void ConfirmReset()
    {
        DialogResult answer = Eto.Forms.MessageBox.Show(
            this,
            Localization.LocalizeString("Removes all agents and restores the built-in ones. Saved API keys are kept.", 323),
            Localization.LocalizeString("Reset Agents?", 324),
            MessageBoxButtons.YesNo,
            MessageBoxType.Warning,
            MessageBoxDefaultButton.No);

        if (answer == DialogResult.Yes)
            Model.Reset();
    }

    private void ConfirmRestore(AgentItemViewModel agent)
    {
        DialogResult answer = Eto.Forms.MessageBox.Show(
            this,
            Localization.LocalizeString("Reverts the agent back to its original settings. Saved API keys are kept.", 325),
            string.Format(Localization.LocalizeString("Restore {0} to Defaults?", 326), agent.DisplayName),
            MessageBoxButtons.YesNo,
            MessageBoxType.Question,
            MessageBoxDefaultButton.No);

        if (answer == DialogResult.Yes)
            Model.Restore(agent);
    }

    private void Track(NotifyCollectionChangedEventArgs change)
    {
        if (change.Action == NotifyCollectionChangedAction.Reset)
            Details.Clear();

        if (change.OldItems is not null)
        {
            foreach (AgentItemViewModel gone in change.OldItems.OfType<AgentItemViewModel>())
                Details.Remove(gone);
        }

        if (change.NewItems?.OfType<AgentItemViewModel>().LastOrDefault() is AgentItemViewModel { IsNew: true } added)
            fresh = added;
    }

    private GridView AgentList()
    {
        GridView grid = new()
        {
            ShowHeader = false,
            AllowMultipleSelection = false,
            AllowEmptySelection = true,
            Border = BorderType.Line,
            GridLines = GridLines.None,
            RowHeight = RowHeight,
            DataStore = Model.Agents,
        };
        grid.Columns.Add(new GridColumn
        {
            DataCell = AgentCell(),
            Expand = true,
            Resizable = false,
            Sortable = false,
            CellToolTipBinding = Binding.Property((AgentItemViewModel m) => m.ToolTip),
        });
        grid.ContextMenu = AgentMenu(grid);
        return grid;
    }

    // One column per grid: WPF's DataGrid starves a column beside a star column as the grid resizes (RH-101217).
    private CustomCell AgentCell() => new()
    {
        CreateCell = args =>
        {
            RowTextView view = new();
            view.TextBinding.BindDataContext((AgentItemViewModel m) => m.Text, DualBindingMode.OneWay);
            view.TextColorBinding.Bind(Binding.Property(args, (CellEventArgs a) => a.CellTextColor), DualBindingMode.OneWay);
            view.IsSelectedBinding.Bind(Binding.Property(args, (CellEventArgs a) => a.IsSelected), DualBindingMode.OneWay);

            DefaultStar star = new() { Width = StarWidth };
            star.IsDefaultBinding.BindDataContext((AgentItemViewModel m) => m.IsDefault, DualBindingMode.OneWay);
            star.IsAvailableBinding.BindDataContext((AgentItemViewModel m) => m.Enabled, DualBindingMode.OneWay);
            star.Pressed += (_, _) =>
            {
                if (star.DataContext is AgentItemViewModel agent)
                    Model.MakeDefault(agent);
            };

            return new TableLayout { Rows = { new TableRow(new TableCell(view, true), new TableCell(star)) } };
        },
        ConfigureCell = (args, control) => control.DataContext = args.Item,
    };

    private ContextMenu AgentMenu(GridView grid)
    {
        AgentItemViewModel? target = null;
        CheckMenuItem isDefault = new() { Text = Localization.LocalizeString("Default Agent", 327) };
        CheckMenuItem enabled = new() { Text = Localization.LocalizeString("Enabled", 328) };
        ButtonMenuItem duplicate = new() { Text = Localization.LocalizeString("Duplicate", 329) };
        ButtonMenuItem restore = new() { Text = Localization.LocalizeString("Restore Defaults", 330) };
        ButtonMenuItem remove = new() { Text = Localization.LocalizeString("Remove", 331) };

        isDefault.Click += (_, _) =>
        {
            if (target is not null)
                Model.MakeDefault(target);
        };
        enabled.Click += (_, _) =>
        {
            if (target is not null)
                target.Enabled = !target.Enabled;
        };
        duplicate.Click += (_, _) =>
        {
            if (target is not null)
                Model.Duplicate(target);
        };
        restore.Click += (_, _) =>
        {
            if (target is not null)
                ConfirmRestore(target);
        };
        remove.Click += (_, _) =>
        {
            if (target is not null)
                AgentRemoval.Confirm(grid, Model, target);
        };

        ContextMenu menu = new() { Items = { isDefault, enabled, new SeparatorMenuItem(), duplicate, restore, remove } };
        menu.Opening += (_, _) =>
        {
            target = grid.GetCellAt(grid.PointFromScreen(Mouse.Position))?.Item as AgentItemViewModel ?? grid.SelectedItem as AgentItemViewModel;
            foreach (MenuItem item in new MenuItem[] { isDefault, enabled, duplicate, remove })
                item.Enabled = target is not null;
            isDefault.Enabled = target is { Enabled: true };
            restore.Enabled = target is not null && Model.CanRestore(target);
            isDefault.Checked = target?.IsDefault == true;
            enabled.Checked = target?.Enabled == true;
        };
        return menu;
    }

    private ContextMenu AddMenu()
    {
        ContextMenu menu = new();
        foreach (AgentTemplateGroup group in Model.TemplateGroups)
        {
            ButtonMenuItem submenu = new() { Text = group.Label };
            foreach (AgentSettings template in group.Templates)
            {
                ButtonMenuItem item = new() { Text = template.Name };
                item.Click += (_, _) => Model.AddFromTemplate(template);
                submenu.Items.Add(item);
            }

            menu.Items.Add(submenu);
        }

        if (menu.Items.Count > 0)
            menu.Items.Add(new SeparatorMenuItem());

        ButtonMenuItem api = new() { Text = Localization.LocalizeString("Custom API Endpoint", 332) };
        api.Click += (_, _) => Model.AddCustom(AgentKind.Api);
        ButtonMenuItem local = new() { Text = Localization.LocalizeString("Custom Local Server", 333) };
        local.Click += (_, _) => Model.AddCustom(AgentKind.Local);
        menu.Items.Add(api);
        menu.Items.Add(local);
        return menu;
    }

    private static Control PageProblem()
    {
        Label problem = Note(string.Empty, Palette.Danger);
        problem.TextBinding.BindDataContext((AgentsPageViewModel m) => m.PageProblem, DualBindingMode.OneWay);
        Panel banner = new() { Padding = new Padding(0, 0, 0, 8), Content = problem };
        banner.BindDataContext(control => control.Visible, (AgentsPageViewModel m) => m.HasPageProblem, DualBindingMode.OneWay);
        return banner;
    }

    private static Control Banner(Control content, bool isVisible) => new Panel
    {
        Padding = new Padding(0, 0, 0, 8),
        Content = content,
        Visible = isVisible,
    };

    private static Label Note(string text, Color colour) => new() { Text = text, TextColor = colour, Wrap = WrapMode.Word };
}
