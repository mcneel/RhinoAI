using Eto.Drawing;
using Eto.Forms;

using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal sealed class PermissionsPage : Panel
{
    private const int RowHeight = 40;
    private const int MaxPlugInRows = 4;
    private const int HeadingGap = 6;
    private const int TrailingGap = 12;
    private const int TrailingInset = 6;
    private const int ReservedTextWidth = 160;
    private const int ToolRowChrome = 64;

    public PermissionsPage(PermissionsPageViewModel model)
    {
        Model = model;
        DataContext = model;
        Tree = ServerTree();

        TableLayout layout = new() { Spacing = new Size(5, 5) };
        layout.Rows.Add(new TableRow(DefaultPermissionBox()));
        layout.Rows.Add(new TableRow(ServersHeader()));
        layout.Rows.Add(new TableRow(ServersList()) { ScaleHeight = true });
        layout.Rows.Add(new TableRow(PlugInsSection()));
        Content = layout;
    }

    private PermissionsPageViewModel Model { get; }

    private TreeGridView Tree { get; }

    private static Control DefaultPermissionBox()
    {
        SegmentedPicker<Permissability> picker = PermissionChoices.Picker();
        picker.ValueBinding.BindDataContext((PermissionsPageViewModel m) => m.DefaultPermission);

        StackLayout text = new()
        {
            Spacing = 2,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Items = { Heading(Localization.LocalizeString("Default permission", 436)) },
        };

        return PickerRow(text, picker, 0);
    }

    private Control ServersHeader()
    {
        Button add = new()
        {
            Text = Localization.LocalizeString("Add MCP", 437),
        };
        add.Click += (_, _) => ShowServerDialog(null);

        SearchBox search = new() { PlaceholderText = Localization.LocalizeString("Search tools", 438), Width = 220 };
        search.TextBinding.BindDataContext((PermissionsPageViewModel m) => m.SearchText);
        search.KeyDown += (_, e) =>
        {
            if (e.KeyData == Keys.Enter)
                e.Handled = true;
        };

        return new StackLayout
        {
            Orientation = Orientation.Horizontal,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Padding(0, HeadingGap, 0, 0),
            Spacing = 5,
            Items = { new StackLayoutItem(Heading(Localization.LocalizeString("MCP servers", 439)), true), add, search },
        };
    }

    private Control ServersList()
    {
        Label empty = new()
        {
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextColor = Palette.Secondary,
        };
        empty.TextBinding.BindDataContext((PermissionsPageViewModel m) => m.EmptyText, DualBindingMode.OneWay);
        Scrollable noMatches = new()
        {
            Border = BorderType.Line,
            ExpandContentWidth = true,
            ExpandContentHeight = true,
            Content = empty,
        };

        Panel host = new() { Content = Tree };
        Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PermissionsPageViewModel.HasMatches))
                host.Content = Model.HasMatches ? Tree : noMatches;
        };
        return host;
    }

    private TreeGridView ServerTree()
    {
        TreeGridView tree = new()
        {
            ShowHeader = false,
            AllowMultipleSelection = false,
            AllowEmptySelection = true,
            Border = BorderType.Line,
            GridLines = GridLines.None,
            RowHeight = RowHeight,
        };
        tree.Columns.Add(new GridColumn { DataCell = ServerTreeCell(tree), Expand = true, AutoSize = false, Resizable = false, Sortable = false, CellToolTipBinding = ToolTips() });
        RefitToolsOnResize(tree);
        tree.BindDataContext(view => view.DataStore, (PermissionsPageViewModel m) => m.Tree, DualBindingMode.OneWay);
        tree.Activated += (_, e) =>
        {
            if (e.Item is ServerItemViewModel { Origin: ServerOrigin.Custom } server)
                ShowServerDialog(server);
        };
        tree.ContextMenu = ServerMenu(tree);
        return tree;
    }

    private Control PlugInsSection() => new StackLayout
    {
        Visible = false,
        Spacing = 5,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Items =
        {
            new Panel { Padding = new Padding(0, HeadingGap, 0, 0), Content = Heading(Localization.LocalizeString("Plug-ins", 435)) },
            PlugInsList(),
        },
    };

    private Control PlugInsList()
    {
        if (Model.PlugIns.Count == 0)
            return new Label { Text = Localization.LocalizeString("No plug-ins.", 440), TextColor = Palette.Secondary };

        GridView grid = new()
        {
            ShowHeader = false,
            AllowMultipleSelection = false,
            AllowEmptySelection = true,
            Border = BorderType.Line,
            GridLines = GridLines.None,
            RowHeight = RowHeight,
            DataStore = Model.PlugIns,
            Height = Math.Min(Model.PlugIns.Count, MaxPlugInRows) * (RowHeight + 2) + 2,
        };
        grid.Columns.Add(new GridColumn { DataCell = PlugInCell(), Expand = true, AutoSize = false, Resizable = false, Sortable = false, CellToolTipBinding = ToolTips() });
        return grid;
    }

    private ContextMenu ServerMenu(TreeGridView tree)
    {
        ITreeGridItem? target = null;
        ButtonMenuItem useDefault = new();
        ButtonMenuItem copyTool = new() { Text = Localization.LocalizeString("Copy Tool Name", 441) };
        ButtonMenuItem edit = new() { Text = Localization.LocalizeString("Edit…", 442) };
        ButtonMenuItem remove = new() { Text = Localization.LocalizeString("Remove", 443) };
        SeparatorMenuItem separator = new();
        ButtonMenuItem copyServer = new() { Text = Localization.LocalizeString("Copy Server Name", 444) };

        useDefault.Click += (_, _) =>
        {
            if (target is ToolItemViewModel tool)
                tool.Permission = Permissability.Unset;
        };
        copyTool.Click += (_, _) =>
        {
            if (target is ToolItemViewModel tool)
                Clipboard.Instance.Text = tool.Info.Name;
        };
        edit.Click += (_, _) =>
        {
            if (target is ServerItemViewModel server)
                ShowServerDialog(server);
        };
        remove.Click += (_, _) =>
        {
            if (target is ServerItemViewModel server)
                Model.RemoveServer(server);
        };
        copyServer.Click += (_, _) =>
        {
            if (target is ServerItemViewModel server)
                Clipboard.Instance.Text = server.Name;
        };

        ContextMenu menu = new() { Items = { useDefault, copyTool, edit, remove, separator, copyServer } };
        menu.Opening += (_, _) =>
        {
            target = tree.GetCellAt(tree.PointFromScreen(Mouse.Position))?.Item as ITreeGridItem ?? tree.SelectedItem;
            ToolItemViewModel? tool = target as ToolItemViewModel;
            ServerItemViewModel? server = target as ServerItemViewModel;
            bool isCustom = server?.Origin is ServerOrigin.Custom;

            useDefault.Visible = tool is not null;
            useDefault.Enabled = tool is { Permission: not Permissability.Unset };
            useDefault.Text = tool is null ? string.Empty : string.Format(Localization.LocalizeString("Use Default ({0})", 445), PermissionChoices.Label(tool.Fallback));
            copyTool.Visible = tool is not null;
            edit.Visible = isCustom;
            remove.Visible = isCustom;
            separator.Visible = isCustom;
            copyServer.Visible = server is not null;
        };
        return menu;
    }

    private void ShowServerDialog(ServerItemViewModel? editing)
    {
        McpServerDialogViewModel editor = editing is null ? Model.NewServerEditor() : Model.ServerEditor(editing);
        using McpServerDialog dialog = new(editor);
        if (dialog.ShowModal(this) is not IReadOnlyList<IMcpDefinition> servers)
            return;

        if (Model.SaveServers(editing, servers) is ServerItemViewModel saved)
            Tree.SelectedItem = saved;
    }

    private static Label Heading(string text) => new()
    {
        Text = text,
        Font = SystemFonts.Bold(),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static IIndirectBinding<string> ToolTips() => Binding.Delegate<IRowItem, string>(item => item.ToolTip ?? string.Empty);

    // One column per grid: WPF's DataGrid starves or squeezes a column beside a star column as the grid resizes (RH-101217).
    // One cell kind for servers and tools: Eto's WPF cell recycling can hand a tool row the cell built for a server, which had no picker.
    // Cell state is set only in ConfigureCell; a cell's own size events fire out of step with Eto's recycling.
    private static CustomCell ServerTreeCell(TreeGridView tree) => new()
    {
        CreateCell = args =>
        {
            SegmentedPicker<Permissability> picker = PermissionChoices.Picker();
            picker.ValueBinding.BindDataContext((ToolItemViewModel m) => m.Permission);
            picker.FallbackBinding.BindDataContext((ToolItemViewModel m) => m.Fallback, DualBindingMode.OneWay);
            picker.IsDimmedBinding.BindDataContext((ToolItemViewModel m) => m.IsDimmed, DualBindingMode.OneWay);
            return TrailingRow(RowView(args), picker, TrailingInset);
        },
        ConfigureCell = (args, control) =>
        {
            control.DataContext = args.Item;
            if (control is not TableLayout row || row.FindChild<SegmentedPicker<Permissability>>() is not SegmentedPicker<Permissability> picker)
                return;

            ToolItemViewModel? tool = args.Item as ToolItemViewModel;
            picker.DataContext = tool;
            picker.Visible = tool is not null;
            if (tree.Width > 0)
                picker.FitWithin(ToolPickerRoom(tree));
        },
    };

    private static int ToolPickerRoom(TreeGridView tree) => tree.Width - ToolRowChrome - TrailingInset - TrailingGap - ReservedTextWidth;

    // Reloading a row is what makes Eto call ConfigureCell again, so a resize refits the pickers already on screen.
    private static void RefitToolsOnResize(TreeGridView tree)
    {
        int fittedRoom = int.MinValue;
        bool isQueued = false;
        tree.SizeChanged += (_, _) =>
        {
            if (isQueued)
                return;

            isQueued = true;
            Application.Instance.AsyncInvoke(() =>
            {
                isQueued = false;
                int room = ToolPickerRoom(tree);
                if (tree.Width <= 0 || room == fittedRoom || tree.DataStore is not ITreeGridStore<ITreeGridItem> servers)
                    return;

                fittedRoom = room;
                for (int index = 0; index < servers.Count; index++)
                {
                    if (servers[index] is not ServerItemViewModel { Expanded: true } server)
                        continue;

                    for (int child = 0; child < server.Count; child++)
                        tree.ReloadItem(server[child], false);
                }
            });
        };
    }

    private static CustomCell PlugInCell() => new()
    {
        CreateCell = args =>
        {
            CheckBox box = new()
            {
                Text = Localization.LocalizeString("Enabled", 446),
            };
            box.CheckedBinding
                .Convert(isChecked => isChecked ?? false, isTrusted => (bool?)isTrusted)
                .BindDataContext((PlugInItemViewModel m) => m.IsTrusted);

            TableLayout centered = new()
            {
                Rows =
                {
                    new TableRow { ScaleHeight = true },
                    new TableRow(box),
                    new TableRow { ScaleHeight = true },
                },
            };
            return TrailingRow(RowView(args), centered, TrailingInset);
        },
        ConfigureCell = (args, control) => control.DataContext = args.Item,
    };

    private static RowTextView RowView(CellEventArgs args)
    {
        RowTextView view = new();
        view.TextBinding.BindDataContext((IRowItem m) => m.Text, DualBindingMode.OneWay);
        view.TextColorBinding.Bind(Binding.Property(args, (CellEventArgs a) => a.CellTextColor), DualBindingMode.OneWay);
        view.IsSelectedBinding.Bind(Binding.Property(args, (CellEventArgs a) => a.IsSelected), DualBindingMode.OneWay);
        return view;
    }

    private static TableLayout PickerRow(Control text, SegmentedPicker<Permissability> picker, int inset)
    {
        TableLayout row = TrailingRow(text, picker, inset);
        row.SizeChanged += (_, _) => picker.FitWithin(row.Width - inset - TrailingGap - ReservedTextWidth);
        return row;
    }

    private static TableLayout TrailingRow(Control text, Control trailing, int inset) => new()
    {
        Padding = new Padding(0, 0, inset, 0),
        Spacing = new Size(TrailingGap, 0),
        Rows = { new TableRow(new TableCell(text, true), new TableCell(trailing)) },
    };
}
