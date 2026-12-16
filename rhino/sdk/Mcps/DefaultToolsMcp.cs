namespace Rhino.AI;

/// <summary>
/// A simple default mcp with all the basic tools
/// </summary>
[Experimental("AI0001")]
public sealed class DefaultToolsMcp : MemoryMcp
{

    public const string NAME = "Default_Tools";

    /// <summary>
    /// Creates a default MCP for the given Harness
    /// </summary>
    /// <param name="harness">The harness</param>
    /// <param name="token">The permissions token</param>
    public DefaultToolsMcp(Harness harness, PlugIns.PlugInToken token) : base(NAME)
    {
        // RegisterTool(new Tools.DelegateTool(token)); // TODO : Resolve. Leave for now.
        // RegisterTool(new Tools.Compact()); // TODO : Compaction
        RegisterTool(new Tools.ReadTool());
        RegisterTool(new Tools.WriteTool());
        RegisterTool(new Tools.EditTool());
        RegisterTool(new Tools.ReadSkill((n) => (harness.Skills.TryGetValue(n, out ISkill? skill) && skill is not null) ? skill : skill));
        RegisterTool(new Tools.ListResources(harness));
        RegisterTool(new Tools.ReadResources(harness));
        // RegisterTool(new Tools.ReadURL(harness)); // TODO : Prompt Injection
    }

}
