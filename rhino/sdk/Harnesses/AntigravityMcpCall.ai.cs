using System.Text.Json.Nodes;

namespace Rhino.AI;

// Antigravity runs every MCP tool through its own call_mcp_tool, so the real server and tool are in that call's input.
internal sealed record AntigravityMcpCall(string Server, string Tool, JsonNode? Arguments)
{

    public static AntigravityMcpCall? Read(JsonNode? toolCall)
    {
        if (Text(toolCall?["name"]) != "call_mcp_tool") return null;

        JsonNode? input = toolCall?["rawInput"];
        return Text(input?["ServerName"]) is string server && Text(input?["ToolName"]) is string tool
            ? new AntigravityMcpCall(server, tool, input?["Arguments"])
            : null;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

}
