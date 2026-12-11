using RhinoCommand = Rhino.Commands.Command;
using Rhino.UI;

namespace Rhino.AI;

public class AIPanelCommand : RhinoCommand
{
    public override string EnglishName => LOC.COMMANDNAME("AI");

    protected override string CommandContextHelpUrl => "https://docs.mcneel.com/rhino/9/help/en-us/commands/ai.htm";

    protected override Commands.Result RunCommand(RhinoDoc doc, Commands.RunMode mode)
    {
        if (KillSwitch.NoAI)
        {
            RhinoApp.WriteLine(UI.AdminNotice.AIOff);
            return Commands.Result.Cancel;
        }

        bool visible = Rhino.UI.Panels.IsPanelVisible(UI.AIPanel.PanelId);
        if (visible)
            Rhino.UI.Panels.ClosePanel(UI.AIPanel.PanelId);
        else
            Rhino.UI.Panels.OpenPanel(UI.AIPanel.PanelId);

        return Commands.Result.Success;
    }
}

[Commands.CommandStyle(Commands.Style.Hidden | Commands.Style.ScriptRunner)]
public class AIPanelAliasCommand : RhinoCommand
{
    public override string EnglishName => LOC.COMMANDNAME("AIPanel");

    protected override void OnHelp() => RhinoHelp.Show("commands/ai.htm");

    protected override Commands.Result RunCommand(RhinoDoc doc, Commands.RunMode mode)
        => RhinoApp.RunScript(doc.RuntimeSerialNumber, "AI", false)
         ? Commands.Result.Success : Commands.Result.Cancel;
}
