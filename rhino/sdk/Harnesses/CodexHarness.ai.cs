using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Rhino.AI.Mcps;
using Rhino.AI.Models;

namespace Rhino.AI;

internal sealed class CodexHarness(PlugIns.PlugInToken token) : Harness(token)
{

    // Codex's default "auto" never asks about readOnlyHint tools, so Rhino's Ask and argument rules would not run for them.
    private const string AskRhinoEveryCall = "prompt";

    private static readonly string[] DisabledFeatures = ["shell_tool", "unified_exec", "multi_agent", "goals",
        "view_image", "sleep_tool", "apps", "tool_suggest", "remote_plugin", "browser_use", "computer_use"];

    internal TimeSpan? IdleTimeout { get; set; } = CliSession.DefaultIdleTimeout;

    public override async IAsyncEnumerable<ITurn> StreamLoopAsync(Agent agent, IEnumerable<ITurn> start, [EnumeratorCancellation] CancellationToken token)
    {
        if (agent.Model is not CodexDesktopModel model) yield break;
        string exePath = model.ExePath ?? throw new FileNotFoundException("Codex CLI not found.");

        List<ITurn> turns = [.. start];
        MessageTurn latest = turns.OfType<MessageTurn>().Last(m => m.Role == RoleType.User);
        if (latest.Content.FirstOrDefault(c => c is not TextContent and not ImageContent) is IMessageContent unsupported)
            throw new NotSupportedException($"The Codex harness cannot send {unsupported.GetType().Name}.");

        string prompt = string.Join("\n\n", latest.Content.OfType<TextContent>().Select(t => t.Text));
        string workingDirectory = Config.CurrentWorkingDirectory;
        string? codexHome = agent.UsesLocalSettings ? null : CodexDesktopModel.IsolatedCodexHome;
        string instructions = CliSystemPrompt(turns);

        List<string> launch = [
            CliSession.ExeStamp(exePath),
            workingDirectory,
            codexHome ?? "local settings",
            ThreadParams(agent, model, workingDirectory, instructions, mcp => $"memory:{mcp.Name}", new(StringComparer.OrdinalIgnoreCase)).ToJsonString(),
        ];
        string launchSpec = string.Join("\n", launch);

        using ImagetoFile images = ImagetoFile.Write(latest.Content.OfType<ImageContent>());
        IAsyncEnumerable<ITurn> streamed = CliSession.StreamTurnAsync<CodexProtocol>(
            agent,
            model,
            IdleTimeout,
            launchSpec,
            () => Launch(agent, model, exePath, workingDirectory, codexHome, instructions, launchSpec),
            (codex, begun) => codex.SendAsync(begun, prompt, images.Paths, model.Effort),
            token);

        await foreach (ITurn turn in streamed.ConfigureAwait(false))
            yield return turn;
    }

    internal static JsonObject ClientInfo() => new()
    {
        ["name"] = "rhino",
        ["title"] = "Rhino",
        ["version"] = typeof(CodexHarness).Assembly.GetName().Version?.ToString() ?? "0.0.0",
    };

    internal static ChildProcess NewAppServer(string exePath, string workingDirectory, string? codexHome, Action<string>? reportErrorLine = null)
    {
        List<string> arguments = ["app-server"];
        Dictionary<string, string> environment = new();

        if (codexHome is not null)
        {
            Directory.CreateDirectory(codexHome);
            MoveAsideStrayConfig(codexHome);
            environment["CODEX_HOME"] = codexHome;

            foreach (string feature in DisabledFeatures)
            {
                arguments.Add("--disable");
                arguments.Add(feature);
            }
        }

        return new(exePath, arguments, workingDirectory, environment, reportErrorLine);
    }

    // RhinoAI before 888cf07 wrote a config.toml here whose [mcp_servers.rhino] has no transport, and Codex refuses every call while it is there.
    private static void MoveAsideStrayConfig(string codexHome)
    {
        string config = Path.Combine(codexHome, "config.toml");
        try
        {
            if (!File.Exists(config) || !File.ReadAllText(config).Contains("[mcp_servers.rhino]")) return;

            string aside = config + ".bak";
            File.Delete(aside);
            File.Move(config, aside);
        }
        catch (Exception ex)
        {
            SdkTrace.Caught($"Moving the stray {config} aside", ex);
        }
    }

    // Codex gives every resume failure the same code (-32600), so only the message says the thread is gone.
    internal static StopReason ResumeFailure(string error)
        => error.StartsWith("no rollout found", StringComparison.Ordinal) ? StopReason.InvalidSession : StopReason.Error;

    internal static JsonObject CommandDecision(PermissionReply grant, JsonObject request) => grant switch
    {
        PermissionReply.Once => Decision("accept"),
        PermissionReply.Always when request["proposedExecpolicyAmendment"] is JsonArray amendment
            => Decision(new JsonObject { ["acceptWithExecpolicyAmendment"] = new JsonObject { ["execpolicy_amendment"] = amendment.DeepClone() } }),
        PermissionReply.Always => Decision("acceptForSession"),
        _ => Decision("decline"),
    };

    internal static JsonObject FileChangeDecision(PermissionReply grant) => grant switch
    {
        PermissionReply.Once => Decision("accept"),
        PermissionReply.Always => Decision("acceptForSession"),
        _ => Decision("decline"),
    };

    internal static JsonObject ElicitationReply(PermissionReply grant, JsonNode? meta, bool usesLocalSettings) => grant switch
    {
        PermissionReply.Once => Accept(null),
        PermissionReply.Always => Accept(usesLocalSettings ? LongestPersist(meta) : null),
        _ => new JsonObject { ["action"] = "decline" },
    };

    private static JsonObject Decision(string decision) => new() { ["decision"] = decision };

    private static JsonObject Decision(JsonObject decision) => new() { ["decision"] = decision };

    private static JsonObject Accept(string? persist)
    {
        JsonObject accept = new() { ["action"] = "accept", ["content"] = new JsonObject() };
        if (persist is not null) accept["_meta"] = new JsonObject { ["persist"] = persist };
        return accept;
    }

    // Codex offers only the scopes it can honour, and none at all for a server whose tools are set to "prompt".
    private static string? LongestPersist(JsonNode? meta)
    {
        if (meta?["persist"] is not JsonArray offered) return null;

        string?[] scopes = [.. offered.Select(scope => scope is JsonValue value && value.TryGetValue(out string? text) ? text : null)];
        if (scopes.Contains("always")) return "always";
        if (scopes.Contains("session")) return "session";
        return null;
    }

    private CliSession Launch(Agent agent, CodexDesktopModel model, string exePath, string workingDirectory, string? codexHome, string instructions, string launchSpec)
    {
        List<MemoryMcpManager.McpLease> leases = [];
        ChildProcess? process = null;
        try
        {
            Dictionary<string, Mcp> servers = new(StringComparer.OrdinalIgnoreCase);
            JsonObject threadParams = ThreadParams(agent, model, workingDirectory, instructions, mcp => Lease(agent, mcp, leases), servers);

            process = NewAppServer(exePath, workingDirectory, codexHome, RaiseStandardErrorReceived);
            process.Start();
            return CliSession.Adopt(process, leases, launchSpec, agent.Config.SessionId, session => new CodexProtocol(this, session, exePath, threadParams, servers));
        }
        catch
        {
            process?.Dispose();
            foreach (MemoryMcpManager.McpLease lease in leases)
                lease.Dispose();

            throw;
        }
    }

    private string Lease(Agent agent, MemoryMcp mcp, List<MemoryMcpManager.McpLease> leases)
    {
        MemoryMcpManager.McpLease lease = MemoryMcpManager.RegisterMemoryMcp(agent, this, mcp);
        leases.Add(lease);
        return lease.Uri.AbsoluteUri;
    }

    private JsonObject ThreadParams(Agent agent, CodexDesktopModel model, string workingDirectory, string instructions, Func<MemoryMcp, string> memoryMcpUrl, Dictionary<string, Mcp> servers)
    {
        JsonObject parameters = new() { ["cwd"] = workingDirectory };

        if (!ModelDefinition.IsDefault(model.Name) && !string.IsNullOrEmpty(model.Name))
            parameters["model"] = model.Name;

        if (!agent.UsesLocalSettings)
        {
            parameters["approvalPolicy"] = "on-request";
            parameters["developerInstructions"] = instructions;
            parameters["sandbox"] = "read-only";
            parameters["config"] = new JsonObject
            {
                ["mcp_servers"] = McpServers(agent, memoryMcpUrl, servers),
                ["web_search"] = "disabled",
            };
        }

        return parameters;
    }

    private JsonObject McpServers(Agent agent, Func<MemoryMcp, string> memoryMcpUrl, Dictionary<string, Mcp> servers)
    {
        JsonObject configs = new();
        foreach (Mcp mcp in Mcps.Values)
        {
            if (!mcp.Enabled) continue;

            string[] denied = DeniedTools(agent, mcp.Name);
            if (denied.Contains("*")) continue;

            JsonObject? server = mcp switch
            {
                StdioMcp stdio => new JsonObject
                {
                    ["command"] = stdio.Command,
                    ["args"] = new JsonArray([.. stdio.Args.Select(arg => (JsonNode?)JsonValue.Create(arg))]),
                    ["env"] = new JsonObject(stdio.Env.Select(variable => new KeyValuePair<string, JsonNode?>(variable.Key, JsonValue.Create(variable.Value)))),
                    ["default_tools_approval_mode"] = AskRhinoEveryCall,
                },
                HttpMcp http => new JsonObject
                {
                    ["url"] = http.Url.AbsoluteUri,
                    ["http_headers"] = new JsonObject(http.Headers.Select(header => new KeyValuePair<string, JsonNode?>(header.Key, JsonValue.Create(header.Value)))),
                    ["default_tools_approval_mode"] = AskRhinoEveryCall,
                },
                MemoryMcp memory => MemoryServer(memoryMcpUrl(memory)),
                _ => null,
            };
            if (server is null) continue;

            server["startup_timeout_sec"] = (long)McpTimeouts.Startup.TotalSeconds;
            server["tool_timeout_sec"] = (long)McpTimeouts.ToolCall.TotalSeconds;
            server["disabled_tools"] = new JsonArray([.. denied.Select(tool => (JsonNode?)JsonValue.Create(tool))]);

            string name = ServerName(mcp.Name);
            servers[name] = mcp;
            configs[name] = server;
        }

        return configs;
    }

    // A leased in-memory MCP already runs Rhino's permission chain per call, so letting Codex ask too would prompt twice.
    private static JsonObject MemoryServer(string url) => new() { ["url"] = url, ["default_tools_approval_mode"] = "approve" };

    private static string[] DeniedTools(Agent agent, string mcpName)
        => [.. AIInstances.Preferences.Permissions.ToolsDeniedForAnyArguments(mcpName)
            .Concat(agent.Definition?.Permissions.ToolsDeniedForAnyArguments(mcpName) ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    private static string ServerName(string mcpName)
        => new(mcpName.Select(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-' ? c : '_').ToArray());

}
