using System.Text.Json;

namespace Rhino.AI;

/// <summary>A tool whose input schema came from its MCP server, so models are sent it as declared rather than one rebuilt from <see cref="ITool.Args"/>.</summary>
internal interface IDeclaredSchema
{

    public JsonElement InputSchema { get; }

}
