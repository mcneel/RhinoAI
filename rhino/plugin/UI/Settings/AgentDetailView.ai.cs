using System.Threading;

using Eto.Drawing;
using Eto.Forms;

using Rhino.UI;

using Rhino.AI.Models;
using Rhino.AI.UI.Settings;

namespace Rhino.AI.UI.Settings;

internal sealed class AgentDetailView : Panel
{
    private const int SectionGap = 10;
    private const int FocusRingRoom = 4;
    private const string SavedKeyMask = "000000000000";
    private const int DropDownWidth = 160;
    private const int EffortWidth = 110;
    private const int MinDropDownWidth = 90;
    private const int MinEffortWidth = 70;
    private const int SectionHeaderChrome = 64;
    private const int PickerGap = 6;
    private const int OutputLimitWidth = 80;
    private const int PromptHeight = 110;
    private const float NameGrowth = 3f;

    public AgentDetailView(AgentsPageViewModel page, AgentItemViewModel agent)
    {
        Page = page;
        Agent = agent;
        DataContext = agent;
        Content = new FittedScrollable(new StackLayout
        {
            Padding = new Padding(FocusRingRoom),
            Spacing = SectionGap,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Items = { Header(), Problems(), ModelSection(), ConnectionSection(), PromptSection(), SectionBox.Separator(), RemoveRow() },
        });
    }

    private AgentsPageViewModel Page { get; }

    private AgentItemViewModel Agent { get; }

    private TextBox NameBox { get; } = new()
    {
        Font = SystemFonts.Bold(SystemFonts.Default().Size + NameGrowth),
        PlaceholderText = Localization.LocalizeString("Untitled agent", 285),
    };

    public void FocusName()
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private Control Header()
    {
        TextBox name = NameBox;
        name.TextBinding.BindDataContext((AgentItemViewModel m) => m.Name);

        CheckBox enabled = new()
        {
            Text = Localization.LocalizeString("Enabled", 286),
        };
        enabled.CheckedBinding
            .Convert(isChecked => isChecked ?? false, isOn => (bool?)isOn)
            .BindDataContext((AgentItemViewModel m) => m.Enabled);

        StackLayout text = new()
        {
            Spacing = 2,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Items = { name },
        };
        if (Agent.Subtitle.Length > 0)
            text.Items.Add(new Label { Text = Agent.Subtitle, TextColor = Palette.Secondary });

        return new TableLayout
        {
            Spacing = new Size(16, 0),
            Rows = { new TableRow(new TableCell(text, true), new TableCell(Centred(enabled))) },
        };
    }

    private static Control Problems()
    {
        Label problems = new() { TextColor = Palette.Danger, Wrap = WrapMode.Word };
        problems.TextBinding.BindDataContext((AgentItemViewModel m) => m.ProblemText, DualBindingMode.OneWay);
        problems.BindDataContext(control => control.Visible, (AgentItemViewModel m) => m.HasProblems, DualBindingMode.OneWay);
        return problems;
    }

    private SectionBox ModelSection()
    {
        DropDown choices = new() { Width = DropDownWidth };
        choices.ItemTextBinding = Binding.Property((ModelItemViewModel m) => m.Label);
        bool isFilling = false;
        void Fill()
        {
            isFilling = true;
            choices.DataStore = Agent.NamedModels;
            choices.SelectedValue = Agent.EffectiveModel;
            choices.Enabled = Agent.HasNamedModels;
            isFilling = false;
        }

        Fill();
        choices.SelectedValueChanged += (_, _) =>
        {
            if (!isFilling && choices.SelectedValue is ModelItemViewModel chosen)
                Agent.EffectiveModel = chosen;
        };
        Agent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AgentItemViewModel.NamedModels) or nameof(AgentItemViewModel.EffectiveModel))
                Fill();
        };

        DropDown? efforts = Agent.HasEfforts ? EffortChoices() : null;
        Control pickers = efforts is null
            ? choices
            : new StackLayout { Orientation = Orientation.Horizontal, Spacing = PickerGap, Items = { choices, efforts } };

        string title = Localization.LocalizeString("Models", 287);
        SectionBox box = new(title, null, Centred(pickers), ModelsEditor());
        box.IsExpandedBinding.Bind(Page, (AgentsPageViewModel m) => m.IsModelExpanded);

        int reserved = SectionHeaderChrome + (int)Math.Ceiling(SystemFonts.Bold().MeasureString(title).Width);
        box.SizeChanged += (_, _) => FitPickers(box.Width - reserved, choices, efforts);
        return box;
    }

    private static void FitPickers(int available, DropDown choices, DropDown? efforts)
    {
        int natural = DropDownWidth + (efforts is null ? 0 : PickerGap + EffortWidth);
        int least = MinDropDownWidth + (efforts is null ? 0 : PickerGap + MinEffortWidth);
        float scale = Math.Min(1f, (float)Math.Max(available, least) / natural);
        choices.Width = Math.Max(MinDropDownWidth, (int)(DropDownWidth * scale));
        if (efforts is not null)
            efforts.Width = Math.Max(MinEffortWidth, (int)(EffortWidth * scale));
    }

    private DropDown EffortChoices()
    {
        DropDown efforts = new()
        {
            Width = EffortWidth,
            DataStore = Agent.Efforts,
            ItemTextBinding = Binding.Delegate((string effort) => EffortLabels.Localize(effort)),
        };
        efforts.SelectedValue = Agent.Effort;
        efforts.SelectedValueChanged += (_, _) =>
        {
            if (efforts.SelectedValue is string chosen)
                Agent.Effort = chosen;
        };
        return efforts;
    }

    private Control ModelsEditor()
    {
        Panel rows = new();
        TextBox? lastId = null;
        List<(ModelItemViewModel Model, RemoveGlyphButton Remove)> removes = [];
        void ShowRemovable()
        {
            foreach ((ModelItemViewModel model, RemoveGlyphButton remove) in removes)
            {
                remove.CanRemove = Agent.CanRemoveModel(model);
                remove.ToolTip = remove.CanRemove ? null : Localization.LocalizeString("This is the default model. Choose another default to remove it.", 288);
            }
        }
        void Rebuild()
        {
            removes.Clear();
            rows.Content = ModelRows(out lastId, removes);
            ShowRemovable();
        }
        Rebuild();
        Agent.Models.CollectionChanged += (_, _) => Rebuild();
        Agent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentItemViewModel.EffectiveModel))
                ShowRemovable();
        };

        Button add = new() { Text = Localization.LocalizeString("Add Model", 289) };
        add.Click += (_, _) =>
        {
            Agent.AddModel();
            Application.Instance.AsyncInvoke(() => lastId?.Focus());
        };

        StackLayout buttons = new() { Orientation = Orientation.Horizontal, Spacing = 6, Items = { add } };
        if (Agent.IsLocal)
            buttons.Items.Add(LoadModelsButton());

        Label note = new() { Wrap = WrapMode.Word };
        note.TextBinding.BindDataContext((AgentItemViewModel m) => m.ModelsNoteText, DualBindingMode.OneWay);
        note.BindDataContext(control => control.Visible, (AgentItemViewModel m) => m.HasModelsNote, DualBindingMode.OneWay);
        void Colour() => note.TextColor = Agent.IsModelsNoteError ? Palette.Danger : Palette.Secondary;
        Colour();
        Agent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentItemViewModel.IsModelsNoteError))
                Colour();
        };

        return new TableLayout
        {
            Spacing = new Size(0, 8),
            Rows = { new TableRow(rows), new TableRow(buttons), new TableRow(note) },
        };
    }

    private Control ModelRows(out TextBox? lastId, List<(ModelItemViewModel Model, RemoveGlyphButton Remove)> removes)
    {
        lastId = null;
        if (Agent.Models.Count == 0)
            return Note(Localization.LocalizeString("No models yet.", 290));

        TableLayout table = new() { Spacing = new Size(6, 6) };
        TableRow header = new(new TableCell(Heading(Localization.LocalizeString("Name", 291)), true), new TableCell(Heading(Localization.LocalizeString("ID", 292)), true));
        if (Agent.CanLimitOutput)
            header.Cells.Add(new TableCell(Heading(Localization.LocalizeString("Max output", 293))));
        header.Cells.Add(new TableCell(null, false));
        table.Rows.Add(header);
        foreach (ModelItemViewModel model in Agent.Models)
        {
            TextBox name = new() { DataContext = model };
            name.TextBinding.BindDataContext((ModelItemViewModel m) => m.Name);
            TextBox id = new() { DataContext = model, Font = Mono() };
            id.TextBinding.BindDataContext((ModelItemViewModel m) => m.Id);
            RemoveGlyphButton remove = new();
            remove.Click += (_, _) => Agent.RemoveModel(model);
            removes.Add((model, remove));

            TableRow row = new(new TableCell(name, true), new TableCell(id, true));
            if (Agent.CanLimitOutput)
                row.Cells.Add(new TableCell(OutputLimitBox(model)));
            row.Cells.Add(new TableCell(Centred(remove)));
            table.Rows.Add(row);
            lastId = id;
        }

        return table;
    }

    private static TextBox OutputLimitBox(ModelItemViewModel model)
    {
        TextBox limit = new()
        {
            DataContext = model,
            Width = OutputLimitWidth,
            PlaceholderText = Localization.LocalizeString("Default", 294)
        };
        limit.TextBinding.BindDataContext((ModelItemViewModel m) => m.MaxOutputTokens);
        return limit;
    }

    private Button LoadModelsButton()
    {
        Button load = new() { Text = Localization.LocalizeString("Load from Server", 295) };
        load.BindDataContext(control => control.Enabled, (AgentItemViewModel m) => m.CanLoadModels, DualBindingMode.OneWay);
        CancellationTokenSource? inFlight = null;
        load.UnLoad += (_, _) => inFlight?.Cancel();
        load.Click += async (_, _) =>
        {
            using CancellationTokenSource stop = new();
            inFlight = stop;
            load.Enabled = false;
            ModelsResult? result = null;
            try
            {
                result = await Agent.FetchModelsAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                // The view went away while the server was answering, so there is nothing to show.
            }
            finally
            {
                inFlight = null;
            }

            Application.Instance.AsyncInvoke(() =>
            {
                if (result is not null)
                    Agent.UseFetched(result);
                load.Enabled = Agent.CanLoadModels;
            });
        };
        return load;
    }

    private SectionBox ConnectionSection()
    {
        StatusGlyph glyph = new();
        glyph.ToneBinding.BindDataContext((AgentItemViewModel m) => m.ConnectionTone, DualBindingMode.OneWay);
        glyph.BindDataContext(control => control.ToolTip, (AgentItemViewModel m) => m.ConnectionText, DualBindingMode.OneWay);

        Control body = Agent.Connection switch
        {
            CliConnectionViewModel cli => CliBody(cli),
            ApiConnectionViewModel api => ApiBody(api),
            LocalConnectionViewModel local => LocalBody(local),
            _ => throw new InvalidOperationException("Unknown connection."),
        };
        body.DataContext = Agent.Connection;

        SectionBox box = new(Localization.LocalizeString("Connection", 296), null, Centred(glyph), body);
        box.IsExpandedBinding.Bind(Page, (AgentsPageViewModel m) => m.IsConnectionExpanded);
        return box;
    }

    private Control CliBody(CliConnectionViewModel cli)
    {
        Panel rows = new();
        void Rebuild() => rows.Content = PathRows(cli);
        Rebuild();
        cli.Paths.CollectionChanged += (_, _) => Rebuild();

        Button add = new() { Text = Localization.LocalizeString("Add Path", 297) };
        add.Click += (_, _) =>
        {
            cli.Add(string.Empty);
            Application.Instance.AsyncInvoke(() => LastTextBox(rows)?.Focus());
        };
        Button browse = new() { Text = Localization.LocalizeString("Browse…", 298) };
        browse.Click += (_, _) =>
        {
            using Eto.Forms.OpenFileDialog dialog = new() { Title = Localization.LocalizeString("Choose the App", 299) };
            if (dialog.ShowDialog(this) == DialogResult.Ok)
                cli.Add(dialog.FileName);
        };

        CheckBox ownSettings = new()
        {
            Text = Localization.LocalizeString("Use local settings", 300),
        };
        ownSettings.CheckedBinding
            .Convert(isChecked => isChecked ?? false, isOn => (bool?)isOn)
            .BindDataContext((CliConnectionViewModel m) => m.UseLocalSettings);

        return new TableLayout
        {
            Spacing = new Size(0, 6),
            Rows =
            {
                new TableRow(rows),
                new TableRow(new StackLayout { Orientation = Orientation.Horizontal, Spacing = 6, Items = { add, browse } }),
                new TableRow(new Panel { Padding = new Padding(0, 6, 0, 0), Content = ownSettings }),
            },
        };
    }

    private static Control PathRows(CliConnectionViewModel cli)
    {
        if (cli.Paths.Count == 0)
            return Note(Localization.LocalizeString("No search paths yet.", 301));

        TableLayout table = new() { Spacing = new Size(6, 6) };
        foreach (SearchPathItemViewModel path in cli.Paths)
        {
            TextBox text = new() { DataContext = path, Font = Mono() };
            text.TextBinding.BindDataContext((SearchPathItemViewModel m) => m.Text);
            RemoveGlyphButton remove = new();
            remove.Click += (_, _) => cli.Remove(path);
            table.Rows.Add(new TableRow(new TableCell(text, true), new TableCell(Centred(remove))));
        }

        return table;
    }

    private static Control ApiBody(ApiConnectionViewModel api)
    {
        TextBox host = new() { PlaceholderText = "https://api.example.com", Font = Mono() };
        host.TextBinding.BindDataContext((ApiConnectionViewModel m) => m.Host);

        EnumDropDown<ProtocolKind> protocol = ProtocolDropDown();
        protocol.SelectedValueBinding.BindDataContext((ApiConnectionViewModel m) => m.Protocol);

        PasswordBox key = KeyBox(api);

        Button keyButton = new();
        keyButton.TextBinding.BindDataContext((ApiConnectionViewModel m) => m.KeyButtonText, DualBindingMode.OneWay);
        keyButton.BindDataContext(control => control.Enabled, (ApiConnectionViewModel m) => m.IsKeyButtonEnabled, DualBindingMode.OneWay);
        keyButton.Click += (_, _) => api.PressKeyButton();

        return new TableLayout
        {
            Spacing = new Size(0, 6),
            Rows =
            {
                new TableRow(Heading(Localization.LocalizeString("Endpoint", 302))),
                new TableRow(host),
                new TableRow(new Panel { Padding = new Padding(0, 6, 0, 0), Content = Heading(Localization.LocalizeString("Protocol", 303)) }),
                new TableRow(Centred(protocol)),
                new TableRow(new Panel { Padding = new Padding(0, 6, 0, 0), Content = Heading(Localization.LocalizeString("API key", 304)) }),
                new TableRow(new TableLayout { Spacing = new Size(6, 0), Rows = { new TableRow(new TableCell(key, true), new TableCell(Centred(keyButton))) } }),
            },
        };
    }

    private static Control LocalBody(LocalConnectionViewModel local)
    {
        TextBox host = new() { PlaceholderText = "http://localhost:1234", Font = Mono() };
        host.TextBinding.BindDataContext((LocalConnectionViewModel m) => m.Host);

        EnumDropDown<ProtocolKind> protocol = ProtocolDropDown();
        protocol.SelectedValueBinding.BindDataContext((LocalConnectionViewModel m) => m.Protocol);

        return new TableLayout
        {
            Spacing = new Size(0, 6),
            Rows =
            {
                new TableRow(Heading(Localization.LocalizeString("Server URL", 305))),
                new TableRow(host),
                new TableRow(new Panel { Padding = new Padding(0, 6, 0, 0), Content = Heading(Localization.LocalizeString("Protocol", 306)) }),
                new TableRow(Centred(protocol)),
            },
        };
    }

    private static EnumDropDown<ProtocolKind> ProtocolDropDown() => new()
    {
        GetText = ProtocolLabel,
    };

    private static string ProtocolLabel(ProtocolKind protocol) => protocol switch
    {
        ProtocolKind.Default => Localization.LocalizeString("Default", 307),
        ProtocolKind.Messages => "Anthropic Messages",
        ProtocolKind.Completions => "OpenAI Chat Completions",
        ProtocolKind.Responses => "OpenAI Responses",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, null),
    };

    // A saved key is never read back, so the box shows a stand-in until someone types a new one.
    private static PasswordBox KeyBox(ApiConnectionViewModel api)
    {
        PasswordBox key = new();
        bool isMasked = false;
        void Show()
        {
            if (key.HasFocus)
                return;

            isMasked = api.KeyText.Length == 0 && api.HasSavedKey;
            key.Text = isMasked ? SavedKeyMask : api.KeyText;
        }

        key.TextChanged += (_, _) =>
        {
            if (!isMasked)
                api.KeyText = key.Text;
        };
        key.GotFocus += (_, _) =>
        {
            if (!isMasked)
                return;

            isMasked = false;
            key.Text = string.Empty;
        };
        key.LostFocus += (_, _) => Show();
        api.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ApiConnectionViewModel.KeyText) or nameof(ApiConnectionViewModel.HasSavedKey))
                Show();
        };
        Show();
        return key;
    }

    private SectionBox PromptSection()
    {
        TextArea prompt = new()
        {
            Wrap = true,
            Height = PromptHeight,
        };
        prompt.TextBinding.BindDataContext((AgentItemViewModel m) => m.Prompt);

        SectionBox box = new(Localization.LocalizeString("Prompt", 308), null, null, prompt);
        box.IsExpandedBinding.Bind(Page, (AgentsPageViewModel m) => m.IsPromptExpanded);
        return box;
    }

    private Control RemoveRow()
    {
        Button remove = new() { Text = Localization.LocalizeString("Remove", 309) };
        remove.Click += (_, _) => AgentRemoval.Confirm(this, Page, Agent);
        return new TableLayout(new TableRow(new TableCell(null, true), new TableCell(remove)));
    }

    private static TextBox? LastTextBox(Panel rows) => rows.Children.OfType<TextBox>().LastOrDefault();

    private static Label Heading(string text) => new() { Text = text, Font = SystemFonts.Bold() };

    private static Label Note() => new() { TextColor = Palette.Secondary, Wrap = WrapMode.Word };

    private static Label Note(string text)
    {
        Label note = Note();
        note.Text = text;
        return note;
    }

    private static Font Mono() => Eto.Drawing.Fonts.Monospace(SystemFonts.Default().Size - 1);

    private static Control Centred(Control control) => new StackLayout
    {
        Orientation = Orientation.Horizontal,
        VerticalContentAlignment = VerticalAlignment.Center,
        Items = { control },
    };
}
