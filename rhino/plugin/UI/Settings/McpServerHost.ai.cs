using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal abstract record McpServerStatus
{
    private McpServerStatus() { }

    public sealed record NoDocument : McpServerStatus;
    public sealed record Stopped(string Document) : McpServerStatus;
    public sealed record Running(string Document, int Port) : McpServerStatus;
}

internal abstract record HostProblem
{
    private HostProblem() { }

    public sealed record NoDocument : HostProblem;
    public sealed record NoFreePort : HostProblem;
    public sealed record StartFailed(int Port) : HostProblem;
    public sealed record DisabledByAdministrator : HostProblem;
}

internal static class McpServerHost
{
    public static McpServerStatus Status()
    {
        if (RhinoDoc.ActiveDoc is not RhinoDoc doc)
            return new McpServerStatus.NoDocument();

        string title = string.IsNullOrEmpty(doc.Name) ? Localization.LocalizeString("Untitled", 428) : doc.Name;
        return RhinoAIHost.TryGetPortFor(doc, out int port)
            ? new McpServerStatus.Running(title, port)
            : new McpServerStatus.Stopped(title);
    }

    public static HostProblem? Toggle()
    {
        // RH-100462: DISABLE_RHINO_MCP. The settings page disables the button too; this keeps any other caller
        // from starting or stopping a listener (an agent-only one belongs to the panel).
        if (!AIPolicy.IsMcpAllowed)
            return new HostProblem.DisabledByAdministrator();

        if (RhinoDoc.ActiveDoc is not RhinoDoc doc)
            return new HostProblem.NoDocument();

        if (RhinoAIHost.TryGetPortFor(doc, out _))
        {
            RhinoAIHost.Stop(doc);
            return null;
        }

        if (!RhinoAIHost.TryGetNextPort(out int port))
            return new HostProblem.NoFreePort();

        return RhinoAIHost.StartOrRestart(doc, port, quiet: true) ? null : new HostProblem.StartFailed(port);
    }
}
