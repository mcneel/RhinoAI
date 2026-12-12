namespace Rhino.AI.UI.Settings;

internal sealed class SettingsViewModel : SimpleViewModel
{
    private SettingsViewModel(AgentsPageViewModel? agents, PermissionsPageViewModel? permissions, ConnectionsPageViewModel? connections, UsagePageViewModel? usage)
    {
        Agents = agents;
        Permissions = permissions;
        Connections = connections;
        Usage = usage;
    }

    // Rhino owns the Options page, so the AI panels cannot hold a reference to it and listen here instead.
    public static event EventHandler<EventArgs>? Saved;

    // Null when an administrator turned the feature off, so nothing behind it loads (loading Agents reads API keys from the OS vault).
    public AgentsPageViewModel? Agents { get; }

    public PermissionsPageViewModel? Permissions { get; }

    public ConnectionsPageViewModel? Connections { get; }

    public UsagePageViewModel? Usage { get; }

    public static SettingsViewModel Load() => new(
        KillSwitch.YesAI ? AgentsPageViewModel.Load() : null,
        KillSwitch.YesAI ? PermissionsPageViewModel.Load() : null,
        KillSwitch.YesMCP ? ConnectionsPageViewModel.Load() : null,
        KillSwitch.YesAI ? UsagePageViewModel.Load() : null);

    public bool TryCommit()
    {
        if (Agents is not null && !Agents.TryCommit())
            return false;

        Permissions?.Commit();
        Connections?.Commit();
        RhinoAIPlugin.SavePreferences();
        NotifySaved();
        return true;
    }

    public static void NotifySaved() => Saved?.Invoke(null, EventArgs.Empty);
}
