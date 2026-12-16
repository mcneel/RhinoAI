using System.Text.Json.Serialization;

namespace Rhino.AI;

/// <summary>Context the harness attaches to one request. Not a Human or AI created turn.</summary>
[Experimental("AI0001")]
public sealed record ContextTurn : Turn
{

    [JsonConstructor]
    internal ContextTurn(string data) : base("context")
    {
        Data = data;
        Role = RoleType.User;
    }

    public override ITurn Copy() => this;

}
