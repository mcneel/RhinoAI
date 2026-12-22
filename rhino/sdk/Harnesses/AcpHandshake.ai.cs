using System.Text.Json.Nodes;

namespace Rhino.AI;

internal static class AcpHandshake
{

    public const int ProtocolVersion = 1;

    public static JsonObject Hello() => new()
    {
        ["protocolVersion"] = ProtocolVersion,
        ["clientCapabilities"] = new JsonObject
        {
            ["session"] = new JsonObject { ["notices"] = new JsonObject() },
        },
        ["clientInfo"] = new JsonObject
        {
            ["name"] = "rhino",
            ["title"] = "Rhino",
            ["version"] = typeof(AcpHandshake).Assembly.GetName().Version?.ToString() ?? "0.0.0",
        },
    };

    /// <summary>Names the first thing Rhino needs that the agent did not offer.</summary>
    public static string? Missing(JsonNode? hello, bool isResuming, bool needsHttpMcp)
    {
        if (!(hello?["protocolVersion"] is JsonValue value && value.TryGetValue(out int version) && version == ProtocolVersion))
            return $"version {ProtocolVersion} of the Agent Client Protocol";

        JsonNode? offered = hello["agentCapabilities"];
        if (isResuming && !IsOffered(offered?["loadSession"])) return "reopening a conversation";
        if (needsHttpMcp && !IsOffered(offered?["mcpCapabilities"]?["http"])) return "MCP servers over HTTP";

        return null;
    }

    public static bool IsOffered(JsonNode? capability) => capability is JsonValue value && value.TryGetValue(out bool isOffered) && isOffered;

    public static string? NoticeText(JsonObject update)
    {
        if (update["title"]?.GetValue<string>() is not { Length: > 0 } title) return null;

        return update["description"]?.GetValue<string>() is { Length: > 0 } description ? $"{title}: {description}" : title;
    }

}
