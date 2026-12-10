using Rhino.UI;

using Rhino.AI.UI.Settings;

using RhinoCommand = Rhino.Commands.Command;

namespace Rhino.AI;

public class MCPConnectCommand : RhinoCommand
{
    public override string EnglishName => LOC.COMMANDNAME("MCPConnect");

    protected override Rhino.Commands.Result RunCommand(RhinoDoc doc, Rhino.Commands.RunMode mode)
    {
        AIOptionsPage.Open(SettingsTab.Connections);
        return Rhino.Commands.Result.Success;
    }
}
