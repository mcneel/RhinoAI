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

internal sealed class AntigravityHarness(PlugIns.PlugInToken token) : Harness(token)
{

    internal TimeSpan? IdleTimeout { get; set; } = CliSession.DefaultIdleTimeout;

    private object UsageGate { get; } = new();

    private Task<IReadOnlyList<RateLimitTurn>>? UsageReading { get; set; }

    public override async IAsyncEnumerable<ITurn> StreamLoopAsync(Agent agent, IEnumerable<ITurn> start, [EnumeratorCancellation] CancellationToken token)
    {
        if (agent.Model is not AntigravityDesktopModel model) yield break;
        string exePath = model.ExePath ?? throw new FileNotFoundException("Antigravity CLI not found.");

        List<ITurn> turns = [.. start];
        JsonArray prompt = PromptBlocks(turns.OfType<MessageTurn>().Last(m => m.Role == RoleType.User));
        string workingDirectory = agent.UsesLocalSettings ? Config.CurrentWorkingDirectory : AntigravityHome.EmptyWorkspace;
        string instructions = CliSystemPrompt(turns);

        AntigravityLaunch planned = Plan(agent, model, workingDirectory, instructions, mcp => $"memory:{mcp.Name}");
        List<string> launch = [
            CliSession.ExeStamp(exePath),
            agent.UsesLocalSettings ? "local settings" : AntigravityHome.Folder,
            planned.SessionParams.ToJsonString(),
            .. planned.Options.Select(option => $"{option.Key}={option.Value}"),
        ];
        string launchSpec = string.Join("\n", launch);

        Task<IReadOnlyList<RateLimitTurn>>? usage = StartUsageReadingIfIdle(exePath, workingDirectory);
        bool isUsageShown = usage is null;
        try
        {
            IAsyncEnumerable<ITurn> streamed = CliSession.StreamTurnAsync<AntigravityProtocol>(
                agent,
                model,
                IdleTimeout,
                launchSpec,
                () => Launch(agent, model, exePath, workingDirectory, instructions, launchSpec),
                (antigravity, begun) => antigravity.SendAsync(begun, prompt),
                token);

            await foreach (ITurn turn in streamed.ConfigureAwait(false))
            {
                if (turn is TurnEnd && usage is { Status: TaskStatus.RanToCompletion })
                {
                    isUsageShown = true;
                    foreach (RateLimitTurn limit in await usage.ConfigureAwait(false))
                        yield return limit;
                }

                yield return turn;
            }
        }
        finally
        {
            if (!isUsageShown && usage is not null)
                _ = ReportLaterAsync(usage);
        }
    }

    private Task<IReadOnlyList<RateLimitTurn>>? StartUsageReadingIfIdle(string exePath, string workingDirectory)
    {
        lock (UsageGate)
        {
            if (UsageReading is { IsCompleted: false }) return null;

            UsageReading = AntigravityUsage.ReadAsync(exePath, workingDirectory, CancellationToken.None);
            return UsageReading;
        }
    }

    private async Task ReportLaterAsync(Task<IReadOnlyList<RateLimitTurn>> usage)
    {
        try
        {
            IReadOnlyList<RateLimitTurn> limits = await usage.ConfigureAwait(false);
            if (limits.Count > 0)
                RaisePlanUsageRead(limits);
        }
        catch (Exception ex)
        {
            SdkTrace.Caught("Reading Antigravity's plan usage", ex);
        }
    }

    internal static JsonArray PromptBlocks(MessageTurn message) => new([.. message.Content.Select(ToBlock)]);

    private static JsonNode? ToBlock(IMessageContent content) => content switch
    {
        TextContent text => new JsonObject { ["type"] = "text", ["text"] = text.Text },
        ImageContent image => new JsonObject { ["type"] = "image", ["mimeType"] = image.MediaType, ["data"] = Convert.ToBase64String(image.Bytes) },
        _ => throw new NotSupportedException($"The Antigravity harness cannot send {content.GetType().Name}."),
    };

    private CliSession Launch(Agent agent, AntigravityDesktopModel model, string exePath, string workingDirectory, string instructions, string launchSpec)
    {
        List<MemoryMcpManager.McpLease> leases = [];
        ChildProcess? process = null;
        try
        {
            List<string> arguments = ["acp"];
            if (!agent.UsesLocalSettings)
            {
                AntigravityHome.Prepare();
                arguments.AddRange(["--gemini-dir", AntigravityHome.Folder, "--agent", AntigravityHome.AgentName]);
            }

            AntigravityLaunch launch = Plan(agent, model, workingDirectory, instructions, mcp => Lease(agent, mcp, leases));
            process = new(exePath, arguments, workingDirectory, reportErrorLine: RaiseStandardErrorReceived);
            process.Start();
            return CliSession.Adopt(process, leases, launchSpec, agent.Config.SessionId, session => new AntigravityProtocol(this, session, launch));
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

    internal AntigravityLaunch Plan(Agent agent, AntigravityDesktopModel model, string workingDirectory, string instructions, Func<MemoryMcp, string> memoryMcpUrl)
    {
        Dictionary<string, Mcp> servers = new(StringComparer.OrdinalIgnoreCase);
        JsonObject parameters = new() { ["cwd"] = workingDirectory, ["mcpServers"] = new JsonArray() };

        if (!agent.UsesLocalSettings)
        {
            JsonArray tools = [];
            parameters["mcpServers"] = McpServers(agent, memoryMcpUrl, servers, tools);
            parameters["_meta"] = new JsonObject
            {
                ["antigravity"] = new JsonObject
                {
                    ["systemPrompt"] = new JsonObject { ["append"] = $"{instructions}\n\n{ToolListing(tools)}" },
                },
            };
        }

        Dictionary<string, string> options = [];
        if (!ModelDefinition.IsDefault(model.Name) && !string.IsNullOrEmpty(model.Name))
            options["model"] = model.Name;
        if (model.Effort is string effort)
            options["thought_level"] = effort;

        return new AntigravityLaunch(parameters, options, servers);
    }

    // Antigravity tells the model only the names of MCP tools, so without this it guesses their arguments.
    private static string ToolListing(JsonArray tools)
        => $"Call these MCP tools with call_mcp_tool. Their schemas are complete, so do not look them up first:\n{tools.ToJsonString()}";

    private JsonArray McpServers(Agent agent, Func<MemoryMcp, string> memoryMcpUrl, Dictionary<string, Mcp> servers, JsonArray tools)
    {
        JsonArray configs = [];
        foreach (Mcp mcp in Mcps.Values)
        {
            if (!mcp.Enabled) continue;

            HashSet<string> denied = DeniedTools(agent, mcp.Name);
            if (denied.Contains("*")) continue;

            string name = ServerName(mcp.Name);
            JsonNode? server = mcp switch
            {
                StdioMcp stdio => new JsonObject
                {
                    ["name"] = name,
                    ["command"] = stdio.Command,
                    ["args"] = new JsonArray([.. stdio.Args.Select(arg => (JsonNode?)JsonValue.Create(arg))]),
                    ["env"] = Pairs(stdio.Env),
                },
                HttpMcp http => HttpServer(name, http.Url.AbsoluteUri, Pairs(http.Headers)),
                MemoryMcp memory => HttpServer(name, memoryMcpUrl(memory), []),
                _ => null,
            };
            if (server is null) continue;

            servers[name] = mcp;
            configs.Add(server);

            if (mcp is not MemoryMcp) continue;
            foreach (ITool tool in mcp.Tools.Values.Where(tool => !denied.Contains(tool.Name)))
            {
                JsonNode described = new JsonObject
                {
                    ["ServerName"] = name,
                    ["ToolName"] = tool.Name,
                    ["description"] = tool.Description,
                    ["Arguments"] = McpTools.Describe(tool)["inputSchema"]?.DeepClone(),
                };
                tools.Add(described);
            }
        }

        return configs;
    }

    private static JsonObject HttpServer(string name, string url, JsonArray headers)
        => new() { ["type"] = "http", ["name"] = name, ["url"] = url, ["headers"] = headers };

    private static JsonArray Pairs(IReadOnlyDictionary<string, string> values)
        => new([.. values.Select(pair => (JsonNode?)new JsonObject { ["name"] = pair.Key, ["value"] = pair.Value })]);

    private static HashSet<string> DeniedTools(Agent agent, string mcpName)
        => new(AIInstances.Preferences.Permissions.ToolsDeniedForAnyArguments(mcpName)
            .Concat(agent.Definition?.Permissions.ToolsDeniedForAnyArguments(mcpName) ?? []), StringComparer.OrdinalIgnoreCase);

    private static string ServerName(string mcpName)
        => new([.. mcpName.Select(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-' ? c : '_')]);

}
