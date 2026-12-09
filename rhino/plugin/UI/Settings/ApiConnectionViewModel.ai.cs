using Rhino.UI;

using Rhino.AI.Models;
using Rhino.AI.UI.Settings;

namespace Rhino.AI.UI.Settings;

internal sealed class ApiConnectionViewModel : AgentConnectionViewModel
{
    private string host;
    private ProtocolKind protocol;
    private string? keyName;
    private KeySource savedSource;
    private string keyText = string.Empty;
    private bool isClearing;

    public ApiConnectionViewModel(string host, ProtocolKind protocol, string? keyName, KeySource savedSource, AgentsContext context, Func<string> agentName)
    {
        this.host = host;
        this.keyName = keyName;
        this.savedSource = savedSource;
        this.protocol = protocol;
        Context = context;
        AgentName = agentName;
    }

    public string Host
    {
        get => host;
        set
        {
            if (SetProperty(ref host, value))
                RaisePropertyChanged(nameof(Check));
        }
    }

    public ProtocolKind Protocol
    {
        get => protocol;
        set => SetProperty(ref protocol, value);
    }

    public string KeyText
    {
        get => keyText;
        set
        {
            if (!SetProperty(ref keyText, value))
                return;

            if (value.Trim().Length > 0)
            {
                isClearing = false;
                if (string.IsNullOrWhiteSpace(keyName))
                    UseKeyName(AgentNames.KeyNameFor(AgentName()));
            }

            RaiseKey();
        }
    }

    public KeyChange Key => keyText.Trim().Length > 0 ? new SetKey(keyText) : isClearing ? new ClearKey() : new KeepKey();

    public bool HasSavedKey => savedSource != KeySource.None && !isClearing;

    public string KeyButtonText => Key is KeepKey ? Localization.LocalizeString("Remove", 347) : Localization.LocalizeString("Undo", 348);

    public bool IsKeyButtonEnabled => Key is not KeepKey || savedSource == KeySource.Vault;

    public override AgentStatus Check => HostCheck.Of(host)
        ?? new AgentStatus(HasKey ? AgentStatusKind.Ready : AgentStatusKind.NeedsKey, null);

    private AgentsContext Context { get; }

    private Func<string> AgentName { get; }

    private bool HasKey => (Key, savedSource) switch
    {
        (_, KeySource.Environment) => true,
        (SetKey, _) => true,
        (KeepKey, KeySource.Vault) => true,
        _ => false,
    };

    public void PressKeyButton()
    {
        if (Key is KeepKey)
        {
            isClearing = savedSource == KeySource.Vault;
            RaiseKey();
            return;
        }

        isClearing = false;
        if (keyText.Length > 0)
            KeyText = string.Empty;
        else
            RaiseKey();
    }

    public void FollowName(string previousName, string name)
    {
        if (keyName == AgentNames.KeyNameFor(previousName))
            UseKeyName(AgentNames.KeyNameFor(name));
    }

    public override ConnectionDraft ToDraft() => new ApiConnectionDraft(host, Protocol, keyName, Key);

    public override AgentConnection ToSettings() => new ApiConnection(host, Protocol, keyName, savedSource);

    private void UseKeyName(string name)
    {
        keyName = name;
        savedSource = Context.KeySourceOf(name);
        RaiseKey();
    }

    private void RaiseKey()
    {
        foreach (string property in new[] { nameof(Key), nameof(HasSavedKey), nameof(KeyButtonText), nameof(IsKeyButtonEnabled), nameof(Check) })
            RaisePropertyChanged(property);
    }
}
