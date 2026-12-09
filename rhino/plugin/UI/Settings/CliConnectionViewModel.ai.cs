using System.Collections.ObjectModel;

using Rhino.UI;

using Rhino.AI.UI.Settings;

namespace Rhino.AI.UI.Settings;

internal sealed class CliConnectionViewModel : AgentConnectionViewModel
{
    private bool useLocalSettings;

    public CliConnectionViewModel(HostOs os, IReadOnlyList<SearchPath> windowsPaths, IReadOnlyList<SearchPath> macPaths, bool useLocalSettings)
    {
        Os = os;
        OtherPaths = os == HostOs.Windows ? macPaths : windowsPaths;
        SavedPaths = os == HostOs.Windows ? windowsPaths : macPaths;
        Paths = new ObservableCollection<SearchPathItemViewModel>(SavedPaths.Where(path => path.Enabled).Select(path => Watch(new SearchPathItemViewModel(path.Path))));
        Paths.CollectionChanged += (_, _) => RaiseCheck();
        this.useLocalSettings = useLocalSettings;
    }

    public HostOs Os { get; }

    public ObservableCollection<SearchPathItemViewModel> Paths { get; }

    public bool UseLocalSettings
    {
        get => useLocalSettings;
        set => SetProperty(ref useLocalSettings, value);
    }

    private IReadOnlyList<SearchPath> OtherPaths { get; }

    private IReadOnlyList<SearchPath> SavedPaths { get; }

    private string? ResolvedPath => Paths.Select(path => path.Match).FirstOrDefault(match => match is not null);

    public override AgentStatus Check => ResolvedPath is string path
        ? new AgentStatus(AgentStatusKind.Ready, string.Format(Localization.LocalizeString("Found at {0}", 349), path))
        : new AgentStatus(AgentStatusKind.NotFound, Localization.LocalizeString("Not found on this computer. Install the app, or add the path where it is installed.", 350));

    public SearchPathItemViewModel Add(string text)
    {
        SearchPathItemViewModel path = Watch(new SearchPathItemViewModel(text));
        Paths.Add(path);
        return path;
    }

    public void Remove(SearchPathItemViewModel path) => Paths.Remove(path);

    public override ConnectionDraft ToDraft()
    {
        IReadOnlyList<SearchPath> here = CurrentPaths();
        return Os == HostOs.Windows ? new CliConnectionDraft(here, OtherPaths, UseLocalSettings) : new CliConnectionDraft(OtherPaths, here, UseLocalSettings);
    }

    public override AgentConnection ToSettings()
    {
        IReadOnlyList<SearchPath> here = CurrentPaths();
        return Os == HostOs.Windows ? new CliConnection(here, OtherPaths, UseLocalSettings) : new CliConnection(OtherPaths, here, UseLocalSettings);
    }

    // A saved path that was removed or retyped stays as a disabled entry, so a newer Definitions.json never adds it back.
    private IReadOnlyList<SearchPath> CurrentPaths()
    {
        List<SearchPath> current = [];
        foreach (string text in Paths.Select(path => path.Text.Trim()))
        {
            SearchPath typed = new(text, true);
            if (text.Length > 0 && !current.Any(kept => SearchPath.IsEquals(kept, typed)))
                current.Add(typed);
        }

        foreach (SearchPath saved in SavedPaths)
        {
            if (!current.Any(kept => SearchPath.IsEquals(kept, saved)))
                current.Add(saved with { Enabled = false });
        }

        return current;
    }

    private SearchPathItemViewModel Watch(SearchPathItemViewModel path)
    {
        path.PropertyChanged += (_, _) => RaiseCheck();
        return path;
    }

    private void RaiseCheck() => RaisePropertyChanged(nameof(Check));
}
