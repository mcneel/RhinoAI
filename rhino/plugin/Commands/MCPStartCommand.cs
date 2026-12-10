using Rhino.UI;
using Rhino.Input;
using Rhino.Commands;
using Rhino.Input.Custom;

namespace Rhino.AI;

public class MCPStartCommand : Command
{

    public override string EnglishName => LOC.COMMANDNAME("MCPStart");

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        if (AIPolicy.RefuseIfMcpDisabled()) // RH-100462
            return Result.Cancel;

        GetInteger go = new ();
        go.SetCommandPrompt("MCPStart Port");
        go.AcceptNothing(true);
        go.AcceptEnterWhenDone(true);
        bool hasDefault = RhinoAIHost.TryGetNextPort(out int suggestedPort);
        if (hasDefault)
            go.SetDefaultInteger(suggestedPort);
        go.SetLowerLimit(1, false);
        go.SetUpperLimit(65535, false);
        GetResult res = go.Get();
        // Nothing means Enter pressed; only valid when a default was actually set, otherwise go.Number() yields 0.
        if (res is GetResult.Nothing && !hasDefault) return Result.Cancel;
        if (res is not (GetResult.Number or GetResult.Nothing)) return Result.Cancel;
        int port = go.Number();

        if (RhinoAIHost.StartOrRestart(doc, port))
        {
            // RH-100462: the agent route exists only when the AI tools are allowed.
            string agents = AIPolicy.AreAIToolsAllowed ? " (in-Rhino agents use their own private route)" : string.Empty;
            RhinoApp.WriteLine($"[RhinoAI] MCP server currently running on http://localhost:{port}/{agents}");
            return Result.Success;
        }

        return Result.Failure;
    }
}
