using Rhino.UI;

using InstallResult = Rhino.AI.McpClientConfigInstaller.McpInstallResult;
using InstallState = Rhino.AI.McpClientConfigInstaller.McpInstallState;
using UninstallResult = Rhino.AI.McpClientConfigInstaller.McpUninstallResult;

namespace Rhino.AI.UI.Settings;

internal sealed class ExternalAgentItemViewModel : SimpleViewModel
{
    private InstallState state;
    private AgentProblem? problem;

    public ExternalAgentItemViewModel(McpClientConfigInstaller.McpClient client, InstallState state)
    {
        Client = client;
        this.state = state;
    }

    public McpClientConfigInstaller.McpClient Client { get; }

    public string Name => Client.DisplayName;

    public string ConfigPath => Client.ConfigPath;

    public RowText Text => new(Name, string.Empty, true, Badge, null, state == InstallState.Missing);

    public string ToolTip => state == InstallState.Missing ? string.Format(Localization.LocalizeString("Looked for {0}", 379), Client.AppPath) : ConfigPath;

    public bool HasAction => state != InstallState.Missing;

    public string ActionText => state == InstallState.Installed ? Localization.LocalizeString("Remove", 380) : Localization.LocalizeString("Add", 381);

    public string ActionMenuText => string.Format(state == InstallState.Installed ? Localization.LocalizeString("Remove Rhino from {0}", 382) : Localization.LocalizeString("Add Rhino to {0}", 383), Name);

    public AgentProblem? Problem
    {
        get => problem;
        private set
        {
            if (!SetProperty(ref problem, value))
                return;

            RaisePropertyChanged(nameof(HasProblem));
            RaisePropertyChanged(nameof(ProblemText));
            RaisePropertyChanged(nameof(ProblemAction));
        }
    }

    public bool HasProblem => problem is not null;

    public string ProblemText => problem is AgentProblem current ? Describe(current) : string.Empty;

    public string ProblemAction => problem?.Change switch
    {
        AgentChange.Add => Localization.LocalizeString("Set up by hand", 384),
        AgentChange.Remove => Localization.LocalizeString("Copy config path", 385),
        null => string.Empty,
        _ => throw new InvalidOperationException("Unknown agent change."),
    };

    public void Toggle(IReadOnlyDictionary<string, string> env)
    {
        Problem = state == InstallState.Installed
            ? ProblemOf(AgentChange.Remove, FailureOf(McpClientConfigInstaller.Uninstall(Client)))
            : ProblemOf(AgentChange.Add, FailureOf(McpClientConfigInstaller.Install(Client, env)));
        Refresh(McpClientConfigInstaller.GetState(Client));
    }

    private RowBadge? Badge => state switch
    {
        InstallState.Installed => new RowBadge(Localization.LocalizeString("Added", 386), Palette.Allow),
        InstallState.Missing => new RowBadge(Localization.LocalizeString("Not found", 387), Palette.SeriesOther),
        InstallState.Detected => null,
        _ => throw new InvalidOperationException("Unknown install state."),
    };

    private static AgentProblem? ProblemOf(AgentChange change, AgentFailure? failure)
        => failure is AgentFailure reason ? new AgentProblem(change, reason) : null;

    private static AgentFailure? FailureOf(InstallResult result) => result switch
    {
        InstallResult.Installed or InstallResult.AlreadyInstalled => null,
        InstallResult.Missing => AgentFailure.NotFound,
        InstallResult.Unsupported => AgentFailure.Unsupported,
        InstallResult.Failed => AgentFailure.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, null),
    };

    private static AgentFailure? FailureOf(UninstallResult result) => result switch
    {
        UninstallResult.Uninstalled or UninstallResult.NotInstalled => null,
        UninstallResult.Missing => AgentFailure.NotFound,
        UninstallResult.Unsupported => AgentFailure.Unsupported,
        UninstallResult.Failed => AgentFailure.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, null),
    };

    private string Describe(AgentProblem current) => (current.Change, current.Failure) switch
    {
        (_, AgentFailure.NotFound) => string.Format(Localization.LocalizeString("{0} was not found. Looked for {1}.", 388), Name, Client.AppPath),
        (AgentChange.Add, AgentFailure.Unsupported) => $"Could not add Rhino to {Name}. Its config is in a shape that cannot be edited safely, so add the snippet by hand.",
        (AgentChange.Add, AgentFailure.Failed) => $"Could not add Rhino to {Name}. The command history has the details.",
        (AgentChange.Remove, AgentFailure.Unsupported) => $"Could not remove Rhino from {Name}. Its config is in a shape that cannot be edited safely, so remove the rhino entry by hand.",
        (AgentChange.Remove, AgentFailure.Failed) => $"Could not remove Rhino from {Name}. The command history has the details.",
        _ => throw new ArgumentOutOfRangeException(nameof(current), current, null),
    };

    private void Refresh(InstallState next)
    {
        if (!SetProperty(ref state, next, nameof(Text)))
            return;

        foreach (string property in new[] { nameof(ToolTip), nameof(HasAction), nameof(ActionText) })
            RaisePropertyChanged(property);
    }
}
