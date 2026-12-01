using System;
using System.Text.Json.Nodes;
using System.Collections.Generic;

namespace Rhino.AI.Models;

internal static class ToolSchema
{

    public static IEnumerable<(Mcp, ITool)> Tools(Harness harness)
    {
        foreach (Mcp mcp in harness.Mcps.Values)
        {
            if (!mcp.Enabled) continue;
            foreach (ITool tool in mcp.Tools.Values)
                yield return (mcp, tool);
        }
    }

    private const string WireSeparator = "__";

    public static string WireName(string mcpName, string toolName) => $"{mcpName}{WireSeparator}{toolName}";

    public static bool TryParseWireName(string wireName, out string mcpName, out string toolName)
    {
        int split = wireName.IndexOf(WireSeparator, StringComparison.Ordinal);
        if (split <= 0 || split + WireSeparator.Length >= wireName.Length)
        {
            mcpName = string.Empty;
            toolName = string.Empty;
            return false;
        }

        mcpName = wireName[..split];
        toolName = wireName[(split + WireSeparator.Length)..];
        return true;
    }

    public static JsonObject Parameters(ITool tool, Func<ToolArgType, string> typeName) => tool switch
    {
        IDeclaredSchema declared => JsonObject.Create(declared.InputSchema) ?? throw new InvalidOperationException($"{tool.Name}'s declared input schema is not a JSON object."),
        _ => Built(tool.Args, typeName),
    };

    private static JsonObject Built(ToolParameter[] args, Func<ToolArgType, string> typeName)
    {
        JsonObject properties = [];
        JsonArray required = [];

        foreach (ToolParameter arg in args)
        {
            properties[arg.Name] = new JsonObject
            {
                ["type"] = typeName(arg.Type),
                ["description"] = arg.Description,
            };

            // Add(string) binds to the generic overload, which builds a node that cannot serialize without a TypeInfoResolver.
            if (arg.Required)
                required.Add(JsonValue.Create(arg.Name));
        }

        return new JsonObject
        {
            ["type"] = typeName(ToolArgType.Object),
            ["properties"] = properties,
            ["required"] = required,
        };
    }

    public static ToolParameter[] ParseParameters(JsonNode? inputSchema)
    {
        if (inputSchema?["properties"] is not JsonObject properties)
            return [];

        HashSet<string> required = [];
        foreach (JsonNode? name in inputSchema["required"]?.AsArray() ?? [])
        {
            if (name?.ToString() is string value)
                required.Add(value);
        }

        List<ToolParameter> args = new(properties.Count);
        foreach (KeyValuePair<string, JsonNode?> property in properties)
        {
            args.Add(new(
                property.Key,
                property.Value?["description"]?.ToString() ?? "",
                ParseType(property.Value?["type"]?.ToString()),
                required.Contains(property.Key)));
        }

        return [.. args];
    }

    private static ToolArgType ParseType(string? type) => type switch
    {
        "number" => ToolArgType.Number,
        "integer" => ToolArgType.Integer,
        "boolean" => ToolArgType.Boolean,
        "array" => ToolArgType.Array,
        "object" => ToolArgType.Object,
        _ => ToolArgType.String,
    };

}
