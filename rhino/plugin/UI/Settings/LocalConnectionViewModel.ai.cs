using Rhino.UI;

using Rhino.AI.Models;
using Rhino.AI.UI.Settings;

namespace Rhino.AI.UI.Settings;

internal sealed class LocalConnectionViewModel : AgentConnectionViewModel
{
    private string host;
    private ProtocolKind protocol;

    public LocalConnectionViewModel(string host, ProtocolKind protocol, string modelsRoute)
    {
        this.host = host;
        this.protocol = protocol;
        ModelsRoute = modelsRoute;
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

    public string ModelsRoute { get; }

    public override AgentStatus Check => HostCheck.Of(host) ?? new AgentStatus(AgentStatusKind.Ready, null);

    public override ConnectionDraft ToDraft() => new LocalConnectionDraft(host, Protocol, ModelsRoute);

    public override AgentConnection ToSettings() => new LocalConnection(host, Protocol, ModelsRoute);
}
