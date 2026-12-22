using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;

using Rhino.AI.Models;

namespace Rhino.AI;

internal static class AntigravityHome
{

    public const string AgentName = "rhino";

    private const string AgentLimitedToMcpTools = """
        ---
        name: rhino
        description: Works in Rhino through its MCP tools.
        tools: [update_steps, read_file, generate_image]
        mainAgent: true
        subagent: false
        ---
        You work inside Rhino 3D. Act only through the MCP tools you are given, and use generate_image when the user asks for a picture. Rhino shows each picture to the user, so do not give its path.
        """;

    public const string ImageTool = "generate_image";

    // Antigravity silently falls back to its full default agent when it cannot load ours, and only these rules stop that one.
    private const string BuiltInToolsDenied = """
        {
          "permissions": {
            "ask": [ "read_file(*)" ],
            "deny": [
              "write_file(*)",
              "command(*)",
              "unsandboxed(*)",
              "read_url(*)",
              "execute_url(*)"
            ]
          }
        }
        """;

    // generate_image uploads any file it is given and ignores the rules above, so this hook makes agy ask Rhino about each call.
    internal static string ImageHook(bool isWindows)
    {
        const string decision = """{"decision":"force_ask"}""";
        JsonObject handler = new() { ["type"] = "command", ["command"] = isWindows ? $"echo {decision}" : $"echo '{decision}'" };
        JsonObject gate = new() { ["matcher"] = ImageTool, ["hooks"] = new JsonArray(handler) };
        return new JsonObject { ["rhino-image-gate"] = new JsonObject { ["PreToolUse"] = new JsonArray(gate) } }.ToJsonString();
    }

    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RhinoAI", "Antigravity");

    public static string EmptyWorkspace { get; } = Path.Combine(Folder, "workspace");

    private static string ToolSchemas { get; } = Path.Combine(Folder, "antigravity-cli", "mcp") + Path.DirectorySeparatorChar;

    public static bool IsToolSchema(string path) => IsInside(ToolSchemas, path);

    public static string ConversationFolder(Guid sessionId) => Path.Combine(Folder, "antigravity-cli", "brain", sessionId.ToString());

    public static bool IsFromConversation(Guid sessionId, string path)
        => sessionId != Guid.Empty && IsInside(ConversationFolder(sessionId) + Path.DirectorySeparatorChar, path);

    private static bool IsInside(string folder, string path)
        => Path.IsPathRooted(path) && Path.GetFullPath(path).StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    public static ToolParameter[] SavedParameters(string server, string tool)
    {
        string path = Path.Combine(ToolSchemas, server, $"{tool}.json");
        try
        {
            return IsToolSchema(path) && File.Exists(path) ? ToolSchema.ParseParameters(JsonNode.Parse(File.ReadAllText(path))?["parameters"]) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SdkTrace.Caught($"Reading the schema of {server}/{tool}", ex);
            return [];
        }
    }

    public static void Prepare()
    {
        Directory.CreateDirectory(EmptyWorkspace);
        WriteIfChanged(Path.Combine(Folder, "antigravity-cli", "settings.json"), BuiltInToolsDenied);
        WriteIfChanged(Path.Combine(Folder, "config", "hooks.json"), ImageHook(RuntimeInformation.IsOSPlatform(OSPlatform.Windows)));
        WriteIfChanged(Path.Combine(Folder, "config", "agents", $"{AgentName}.md"), AgentLimitedToMcpTools);
    }

    private static void WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content) return;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

}
