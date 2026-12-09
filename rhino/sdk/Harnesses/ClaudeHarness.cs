using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Globalization;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;

using Rhino.AI.Mcps;
using Rhino.AI.Models;

namespace Rhino.AI;

internal sealed class ClaudeHarness(PlugIns.PlugInToken token) : Harness(token)
{

    private static IReadOnlyDictionary<string, string> LaunchEnvironment { get; } = new Dictionary<string, string>
    {
        ["MCP_TIMEOUT"] = ((long)McpTimeouts.Startup.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),

        // Tool search hides Rhino's tool schemas until the model searches for them.
        ["ENABLE_TOOL_SEARCH"] = "false",
    };

    private Task<IReadOnlyList<RateLimitTurn>>? UsageReading { get; set; }

    internal TimeSpan? IdleTimeout { get; set; } = CliSession.DefaultIdleTimeout;

    public override async IAsyncEnumerable<ITurn> StreamLoopAsync(Agent agent, IEnumerable<ITurn> start, [EnumeratorCancellation] CancellationToken token)
    {
        if (agent.Model is not ClaudeDesktopModel model) yield break;
        string exePath = model.ExePath ?? throw new FileNotFoundException("Claude CLI not found.");

        List<ITurn> turns = [.. start];
        string prompt = UserLine(turns.OfType<MessageTurn>().Last(m => m.Role == RoleType.User));
        string workingDirectory = Config.CurrentWorkingDirectory;

        List<string> launch = [
            CliSession.ExeStamp(exePath),
            workingDirectory,
            .. LaunchEnvironment.Select(variable => $"{variable.Key}={variable.Value}"),
            .. Arguments(agent, model, turns, mcp => $"memory:{mcp.Name}"),
        ];
        string launchSpec = string.Join("\n", launch);

        Task<IReadOnlyList<RateLimitTurn>>? usage = StartUsageReadingIfIdle(exePath, workingDirectory);
        bool isUsageShown = usage is null;
        try
        {
            IAsyncEnumerable<ITurn> streamed = CliSession.StreamTurnAsync<ClaudeProtocol>(
                agent,
                model,
                IdleTimeout,
                launchSpec,
                () => Launch(agent, model, exePath, workingDirectory, turns, launchSpec),
                (claude, _) => claude.SendAsync(prompt),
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

    public override async Task<IEnumerable<ITurn>> LoopAsync(Agent agent, IEnumerable<ITurn> start, CancellationToken token)
    {
        if (agent.Model is not ClaudeDesktopModel claudeModel) return [];

        List<ITurn> turns = [];
        await foreach (ITurn turn in StreamLoopAsync(agent, start, token))
        {
            turns.Add(turn);
        }

        return turns;
    }

    private object UsageGate { get; } = new();
    
    private Task<IReadOnlyList<RateLimitTurn>>? StartUsageReadingIfIdle(string exePath, string workingDirectory)
    {
        lock (UsageGate)
        {
            if (UsageReading is { IsCompleted: false }) return null;

            UsageReading = ClaudeUsage.ReadAsync(this, exePath, workingDirectory, CancellationToken.None);
            return UsageReading;
        }
    }

    private async Task ReportLaterAsync(Task<IReadOnlyList<RateLimitTurn>> usage)
    {
        IReadOnlyList<RateLimitTurn> limits;
        try
        {
            limits = await usage.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SdkTrace.Caught("Reading Claude's plan usage", ex);
            return;
        }

        if (limits.Count > 0)
            RaisePlanUsageRead(limits);
    }

    private CliSession Launch(Agent agent, ClaudeDesktopModel model, string exePath, string workingDirectory, IReadOnlyList<ITurn> turns, string launchSpec)
    {
        bool isResume = agent.Config.SessionId != Guid.Empty;
        Guid sessionId = isResume ? agent.Config.SessionId : Guid.NewGuid();

        List<MemoryMcpManager.McpLease> leases = [];
        ChildProcess? process = null;
        try
        {
            List<string> arguments = [
                "-p",
                isResume ? "--resume" : "--session-id",
                sessionId.ToString(),
                .. Arguments(agent, model, turns, mcp => Lease(agent, mcp, leases)),
            ];

            process = new(exePath, arguments, workingDirectory, LaunchEnvironment, RaiseStandardErrorReceived);
            process.Start();
            return CliSession.Adopt(process, leases, launchSpec, sessionId, session => new ClaudeProtocol(this, session));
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

    private List<string> Arguments(Agent agent, ClaudeDesktopModel model, IReadOnlyList<ITurn> turns, Func<MemoryMcp, string> memoryMcpUrl)
    {
        List<string> arguments = [];

        arguments.Add("--permission-prompt-tool");
        arguments.Add("stdio");

        // Model
        //   --model <model>                       Model for the current session. Provide an alias for the latest model (e.g. 'fable', 'opus', or 'sonnet') or a model's full name (e.g. 'claude-fable-5').
        if (!ModelDefinition.IsDefault(model.Name) && !string.IsNullOrEmpty(model.Name))
        {
            arguments.Add("--model");
            arguments.Add(model.Name);
        }

        // --fallback-model <model>              Enable automatic fallback to specified model(s) when the default model is overloaded or not available.
        // process.StartInfo.AddArgument("--fallback-model");
        // process.StartInfo.AddArgument("opus");

        // --effort <level> Effort level for the current session (low, medium, high, xhigh, max)
        if (model.Effort is string effort)
        {
            arguments.Add("--effort");
            arguments.Add(effort);
        }

        arguments.Add("--input-format");
        arguments.Add("stream-json");

        // Output as JSON
        arguments.Add("--output-format");
        arguments.Add("stream-json");

        arguments.Add("--verbose");

        if (!agent.UsesLocalSettings)
        {
            // --allowedTools / --disallowedTools
            arguments.Add("--allowedTools");
            arguments.Add(string.Join(" ", AllowedTools()));

            arguments.Add("--disallowedTools");
            arguments.Add(string.Join(" ", DisallowedTools(agent)));

            // --prompt-suggestions [value]          Enable prompt suggestions
            arguments.Add("--prompt-suggestions");
            arguments.Add("false");

            arguments.Add("--tools");
            arguments.Add("");
            arguments.Add("--setting-sources");
            arguments.Add("");

            // --strict-mcp-config                   Only use MCP servers from --mcp-config, ignoring all other MCP configurations
            arguments.Add("--strict-mcp-config");

            // --mcp-config <configs...>             Load MCP servers from JSON files or strings (space-separated)
            arguments.Add("--mcp-config");
            arguments.Add(McpJson(memoryMcpUrl));

            arguments.Add("--append-system-prompt");
            arguments.Add(CliSystemPrompt(turns));
        }

        arguments.Add("--disable-slash-commands");

        return arguments;
    }

    // A leased in-memory MCP already runs Rhino's permission chain per call, so letting the CLI ask too would prompt twice.
    // Nothing else is pre-approved: the CLI asks Rhino each time, so an "Always" answered mid-conversation needs no restart.
    private IEnumerable<string> AllowedTools()
    {
        foreach (Mcp mcp in Mcps.Values)
        {
            if (mcp.Enabled && mcp is MemoryMcp)
                yield return $"{WirePrefix(mcp.Name)}*";
        }
    }

    private IEnumerable<string> DisallowedTools(Agent agent)
    {
        foreach (Mcp mcp in Mcps.Values)
        {
            if (!mcp.Enabled) continue;

            IEnumerable<string> denied = AIInstances.Preferences.Permissions.ToolsDeniedForAnyArguments(mcp.Name)
                .Concat(agent.Definition?.Permissions.ToolsDeniedForAnyArguments(mcp.Name) ?? []);
            foreach (string tool in denied.Distinct(StringComparer.OrdinalIgnoreCase))
                yield return WirePrefix(mcp.Name) + tool;
        }
    }

    private static Regex NonWireCharacter { get; } = new("[^A-Za-z0-9_-]");

    // Claude swaps every character outside [A-Za-z0-9_-] for '_', one for one, e.g. "claude.ai Google Drive" is mcp__claude_ai_Google_Drive__.
    internal static string WirePrefix(string mcpName)
        => $"mcp__{NonWireCharacter.Replace(mcpName, "_")}__";

    private static string UserLine(MessageTurn message) => new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(message.Content.Select(ToBlock).ToArray()),
        },
    }.ToJsonString();

    private static JsonNode ToBlock(IMessageContent content) => content switch
    {
        TextContent text => new JsonObject { ["type"] = "text", ["text"] = text.Text },
        ImageContent image => ClaudeSerializationConverter.ImageBlock(image),
        _ => throw new NotSupportedException($"The Claude harness cannot send {content.GetType().Name}."),
    };

    // TODO : Pin the MCP protocol era via env var (MCP_PROTOCOL_NEGOTIATION=legacy, undocumented) instead of relying on the discover probe falling back
    private string McpJson(Func<MemoryMcp, string> memoryMcpUrl)
    {
        JsonObject array = new();

        // NOTE : Do the MCP configs need to be done? Can turns not just be run?
        foreach (Mcp mcp in Mcps.Values)
        {
            if (!mcp.Enabled) continue;

            // TODO : MCP's
            if (mcp is StdioMcp stdioMcp)
            {
                array[mcp.Name] = new JsonObject()
                {
                    ["type"] = "stdio",
                    ["command"] = stdioMcp.Command,
                    ["args"] = new JsonArray([.. stdioMcp.Args.Select(arg => JsonValue.Create(arg))]),
                    ["env"] = new JsonObject(ToNode(stdioMcp.Env))
                };
            }
            else if (mcp is HttpMcp httpMcp)
            {
                array[mcp.Name] = new JsonObject()
                {
                    ["type"] = "http",
                    ["url"] = httpMcp.Url.AbsoluteUri,
                    ["headers"] = new JsonObject(ToNode(httpMcp.Headers))
                };
            }
            else if (mcp is MemoryMcp memoryMcp)
            {
                array[mcp.Name] = new JsonObject()
                {
                    ["type"] = "http",
                    ["url"] = memoryMcpUrl(memoryMcp)
                    // "headers": {
                    //     "Authorization": "Bearer ${MCP_TOKEN}",
                    //     "X-Tenant": "mcneel"
                    // }
                };
            }
        }

        foreach (KeyValuePair<string, JsonNode?> server in array)
        {
            if (server.Value is JsonObject config)
                config["timeout"] = (long)McpTimeouts.ToolCall.TotalMilliseconds;
        }

        JsonObject servers = new()
        {
            ["mcpServers"] = array
        };

        // TODO : Options
        string json = servers.ToJsonString();
        return json;
    }

    private static IEnumerable<KeyValuePair<string, JsonNode?>> ToNode(IReadOnlyDictionary<string, string> dict)
    {
        foreach (KeyValuePair<string, string> kvp in dict)
        {
            if (JsonValue.Create(kvp.Value) is not JsonNode node) continue;
            yield return new KeyValuePair<string, JsonNode?>(kvp.Key, node);
        }
    }

}
