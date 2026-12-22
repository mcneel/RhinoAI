namespace Rhino.AI;

[Rhino.Commands.CommandStyle(Rhino.Commands.Style.Hidden)]
public sealed class AntigravityCommand : AgentCommand
{
    public override string EnglishName => "Antigravity";

    private protected override string Vendor => "Google";
}
