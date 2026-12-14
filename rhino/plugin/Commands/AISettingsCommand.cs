using RhinoCommand = Rhino.Commands.Command;
using Rhino.UI;
using Rhino.AI.UI.Settings;

namespace Rhino.AI;

public class AISettingsCommand : RhinoCommand
{

    public override string EnglishName => LOC.COMMANDNAME("AISettings");

    // TODO : Not currently known
    // protected override string CommandContextHelpUrl => "https://docs.mcneel.com/rhino/9/help/en-us/commands/ai-settings.htm";

    protected override Commands.Result RunCommand(RhinoDoc doc, Commands.RunMode mode)
    {
        AIOptionsPage.Open(SettingsTab.Agents);
        return Rhino.Commands.Result.Success;
    }
}
