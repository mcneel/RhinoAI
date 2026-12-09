using Rhino.UI;

using Rhino.AI.UI.Settings;

namespace Rhino.AI.UI.Settings;

internal static class HostCheck
{
    public static AgentStatus? Of(string host)
    {
        if (HttpAddress.IsValid(host))
            return null;

        return host.Trim().Length > 0
            ? new AgentStatus(AgentStatusKind.NeedsUrl, Localization.LocalizeString("Use a full URL that starts with http:// or https://.", 389))
            : new AgentStatus(AgentStatusKind.NeedsUrl, null);
    }
}
