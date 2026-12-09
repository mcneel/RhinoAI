using System.Linq.Expressions;

using Eto.Drawing;
using Eto.Forms;

using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal sealed class McpServerDialog : Dialog<IReadOnlyList<IMcpDefinition>?>
{
    private const int LabelWidth = 90;
    private const int AreaHeight = 58;
    private const int GroupGap = 6;

    public McpServerDialog(McpServerDialogViewModel model)
    {
        DataContext = model;
        Title = model.Title;
        Resizable = true;
        Padding = new Padding(8);
        MinimumSize = new Size(460, 420);
        Size = new Size(560, 500);
        this.UseRhinoStyle();

        Button confirm = new() { Text = model.ConfirmText };
        Button cancel = new() { Text = Localization.LocalizeString("Cancel", 390) };
        confirm.Click += (_, _) =>
        {
            if (model.Confirm() is IReadOnlyList<IMcpDefinition> servers)
                Close(servers);
        };
        cancel.Click += (_, _) => Close(null);
        PositiveButtons.Add(confirm);
        NegativeButtons.Add(cancel);
        DefaultButton = confirm;
        AbortButton = cancel;

        TabControl tabs = new()
        {
            Pages =
            {
                new TabPage { Text = Localization.LocalizeString("Form", 391), Content = FormPage() },
                new TabPage { Text = Localization.LocalizeString("JSON", 392), Content = JsonPage() },
            },
        };
        tabs.SelectedIndexBinding.BindDataContext((McpServerDialogViewModel m) => m.SelectedTab);

        Label error = new() { TextColor = Palette.Danger, Wrap = WrapMode.Word };
        error.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.ErrorText, DualBindingMode.OneWay);
        error.BindDataContext(label => label.Visible, (McpServerDialogViewModel m) => m.HasError, DualBindingMode.OneWay);

        Content = new TableLayout
        {
            Spacing = new Size(5, 5),
            Rows =
            {
                new TableRow(tabs) { ScaleHeight = true },
                new TableRow(error),
            },
        };
    }

    private static Control FormPage()
    {
        TextBox name = new();
        name.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.Name);

        RadioButtonList type = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = new Size(12, 0),
            Items = { Localization.LocalizeString("Command", 393), Localization.LocalizeString("URL", 394) },
        };
        type.SelectedIndexBinding.BindDataContext((McpServerDialogViewModel m) => m.TypeIndex);

        TextBox command = new() { PlaceholderText = Localization.LocalizeString("For example, npx", 395) };
        command.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.Command);

        TextArea arguments = Area();
        arguments.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.Arguments);

        TextArea environment = Area();
        environment.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.Environment);

        TextBox url = new() { PlaceholderText = Localization.LocalizeString("For example, https://example.com/mcp", 396) };
        url.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.Url);

        TextArea headers = Area();
        headers.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.Headers);

        foreach (Control input in new Control[] { name, type, command, arguments, environment, url, headers })
            input.BindDataContext(control => control.Enabled, (McpServerDialogViewModel m) => m.IsFormEnabled, DualBindingMode.OneWay);

        Label formNote = Note();
        formNote.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.FormNote, DualBindingMode.OneWay);
        Panel formNoteRow = new() { Padding = new Padding(0, 0, 0, GroupGap), Content = formNote };
        formNoteRow.BindDataContext(panel => panel.Visible, (McpServerDialogViewModel m) => m.HasFormNote, DualBindingMode.OneWay);

        Label extraNote = Note();
        extraNote.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.ExtraNote, DualBindingMode.OneWay);

        return new TableLayout
        {
            Padding = new Padding(8),
            Rows =
            {
                new TableRow(formNoteRow),
                new TableRow(Group(0, null, Row(Localization.LocalizeString("Name", 397), name), Row(Localization.LocalizeString("Type", 398), type))),
                new TableRow(Group(GroupGap, m => m.IsCommand,
                    Row(Localization.LocalizeString("Command", 399), command),
                    Row(Localization.LocalizeString("Arguments", 400), Hinted(arguments, Localization.LocalizeString("One per line", 401))),
                    Row(Localization.LocalizeString("Environment", 402), Hinted(environment, Localization.LocalizeString("KEY=value, one per line", 403))))),
                new TableRow(Group(GroupGap, m => m.IsUrl,
                    Row(Localization.LocalizeString("URL", 404), url),
                    Row(Localization.LocalizeString("Headers", 405), Hinted(headers, Localization.LocalizeString("Name: value, one per line", 406))))),
                new TableRow(Group(GroupGap * 2, m => m.HasExtraNote, new TableRow(new Panel { Width = LabelWidth }, new TableCell(extraNote, true)))),
                new TableRow { ScaleHeight = true },
            },
        };
    }

    private static Control JsonPage()
    {
        TextArea json = new()
        {
            Font = Eto.Drawing.Fonts.Monospace(SystemFonts.Default().Size),
            Wrap = false,
            AcceptsTab = true,
            SpellCheck = false,
        };
        json.TextBinding.BindDataContext((McpServerDialogViewModel m) => m.Json);

        return new TableLayout
        {
            Padding = new Padding(8),
            Rows = { new TableRow(json) { ScaleHeight = true } },
        };
    }

    private static TableLayout Group(int top, Expression<Func<McpServerDialogViewModel, bool>>? visible, params TableRow[] rows)
    {
        TableLayout group = new() { Padding = new Padding(0, top, 0, 0), Spacing = new Size(8, GroupGap) };
        foreach (TableRow row in rows)
            group.Rows.Add(row);

        if (visible is not null)
            group.BindDataContext(control => control.Visible, visible, DualBindingMode.OneWay);
        return group;
    }

    private static TableRow Row(string text, Control field)
    {
        Label label = new()
        {
            Text = text,
            Width = LabelWidth,
            VerticalAlignment = field is StackLayout ? VerticalAlignment.Top : VerticalAlignment.Center,
        };

        return new TableRow(label, new TableCell(field, true));
    }

    private static StackLayout Hinted(Control field, string hint) => new()
    {
        Spacing = 2,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Items =
        {
            field,
            new Label { Text = hint, TextColor = Palette.Secondary, Font = SystemFonts.Default(SystemFonts.Default().Size - 1) },
        },
    };

    private static TextArea Area() => new()
    {
        Height = AreaHeight,
        AcceptsTab = false,
        AcceptsReturn = true,
        Wrap = false,
        SpellCheck = false,
    };

    private static Label Note() => new()
    {
        TextColor = Palette.Secondary,
        Wrap = WrapMode.Word,
    };
}
