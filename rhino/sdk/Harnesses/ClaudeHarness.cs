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

using Rhino.AI.Models;

namespace Rhino.AI;

internal sealed class ClaudeHarness(PlugIns.PlugInToken token) : Harness(token)
{

    public override async IAsyncEnumerable<ITurn> StreamLoopAsync(Agent agent, IEnumerable<ITurn> start, [EnumeratorCancellation] CancellationToken token)
    {
        if (agent.Model is not ClaudeDesktopModel model) yield break;
        string exePath = model.ExePath ?? throw new FileNotFoundException("Claude CLI not found.");

        string prompt = UserLine(start.OfType<MessageTurn>().Last(m => m.Role == RoleType.User));

        List<ITurn> turns = new(start);

        Guid sessionId = agent.Config.SessionId == Guid.Empty ? Guid.NewGuid() : agent.Config.SessionId;
        using ChildProcess process = CreateClaude(agent, exePath, sessionId, turns, token);
        if (TryStart(process) is ITurn failTurn)
        {
            yield return failTurn;
            yield break;
        }

        using CancellationTokenRegistration _ = token.Register(process.Kill);

        Task<IReadOnlyList<RateLimitTurn>> limits = ClaudeUsage.ReadAsync(this, exePath, Config.CurrentWorkingDirectory, token);

        ClaudeControlChannel channel = new(this, agent, process.StandardInput, token);
        Task writing = channel.SendAsync(prompt);

        bool ended = false;
        await foreach (ITurn turn in StreamLoopAsync(process, agent, sessionId, channel, token))
        {
            if (turn is TurnEnd)
            {
                ended = true;
                foreach (RateLimitTurn limit in await limits.ConfigureAwait(false))
                    yield return limit;
            }

            yield return turn;
        }

        Exception? ex = null;
        try
        {
            await writing;
        }
        catch (IOException) { }
        catch (Exception writeEx)
        {
            ex = writeEx;
        }

        if (ex is not null)
        {
            yield return new MessageTurn(ex.Message, RoleType.System);
        }

        await process.WaitForExitAsync(token);

        // Exit code only when stderr is silent: stderr says why, and "1" does not.
        if (!ended)
        {
            foreach (RateLimitTurn limit in await limits.ConfigureAwait(false))
                yield return limit;

            yield return new TurnEnd(StopReason.Error, process.ErrorTail ?? $"claude exited with code {process.ExitCode} before finishing the turn.");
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

    private static ITurn? TryStart(ChildProcess process)
    {
        try
        {
            process.Start();
            return null;
        }
        catch (Exception ex)
        {
            return new MessageTurn(ex.Message, RoleType.System);
        }
    }

    private ChildProcess CreateClaude(Agent agent, string exePath, Guid sessionId, IEnumerable<ITurn> start, CancellationToken token)
    {
        Dictionary<string, string> environment = new()
        {
            ["MCP_TIMEOUT"] = ((long)McpTimeouts.Startup.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),

            // Tool search hides Rhino's tool schemas until the model searches for them.
            ["ENABLE_TOOL_SEARCH"] = "false",
        };

        List<string> arguments = [];

        arguments.Add("-p");

        arguments.Add(agent.Config.SessionId == Guid.Empty ? "--session-id" : "--resume");
        arguments.Add(sessionId.ToString());

        arguments.Add("--permission-prompt-tool");
        arguments.Add("stdio");

        // Model
        //   --model <model>                       Model for the current session. Provide an alias for the latest model (e.g. 'fable', 'opus', or 'sonnet') or a model's full name (e.g. 'claude-fable-5').
        if (!ModelDefinition.IsDefault(agent.Model?.Name) && !string.IsNullOrEmpty(agent.Model?.Name))
        {
            arguments.Add("--model");
            arguments.Add(agent.Model.Name);
        }

        // --fallback-model <model>              Enable automatic fallback to specified model(s) when the default model is overloaded or not available.
        // process.StartInfo.AddArgument("--fallback-model");
        // process.StartInfo.AddArgument("opus");

        // --effort <level> Effort level for the current session (low, medium, high, xhigh, max)
        if (agent.Definition?.ExplicitEffort is string effort)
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
            arguments.Add(string.Join(" ", AllowedTools(agent)));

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
            arguments.Add(GetMcpJsons(agent));

            arguments.Add("--append-system-prompt");
            arguments.Add(CliSystemPrompt(start));
        }

        arguments.Add("--disable-slash-commands");

        return new(exePath, arguments, Config.CurrentWorkingDirectory, environment, RaiseStandardErrorReceived);
    }

    // A leased in-memory MCP already runs Rhino's permission chain per call, so letting the CLI ask too would prompt twice.
    private IEnumerable<string> AllowedTools(Agent agent)
    {
        foreach (Mcp mcp in Mcps.Values)
        {
            if (!mcp.Enabled) continue;

            if (mcp is MemoryMcp)
            {
                yield return $"{WirePrefix(mcp.Name)}*";
                continue;
            }

            foreach (string tool in PermissionSet.ToolsAllowedForAnyArguments(agent.Definition, mcp.Name))
                yield return WirePrefix(mcp.Name) + tool;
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

    private async IAsyncEnumerable<ITurn> StreamLoopAsync(ChildProcess process, Agent agent, Guid launchedSessionId, ClaudeControlChannel channel, [EnumeratorCancellation] CancellationToken token)
    {
        ClaudeStreamParser parser = new(this, launchedSessionId, reported => agent.Config.SessionId = reported, channel.Answer);
        try
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                foreach (ITurn turn in parser.Parse(line))
                {
                    if (turn is TurnEnd)
                        await channel.CloseAsync().ConfigureAwait(false);

                    yield return turn;
                }
            }
        }
        finally
        {
            DisposeLeases();
        }
    }

    // TODO : Pin the MCP protocol era via env var (MCP_PROTOCOL_NEGOTIATION=legacy, undocumented) instead of relying on the discover probe falling back
    internal string GetMcpJsons(Agent agent)
    {
        JsonObject array = new();

        // NOTE : Do the MCP configs need to be done? Can turns not just be run?
        string mcpJson = string.Empty;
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
                Mcps.MemoryMcpManager.McpLease lease = AI.Mcps.MemoryMcpManager.RegisterMemoryMcp(agent, this, memoryMcp);
                Leases.Add(lease);

                array[mcp.Name] = new JsonObject()
                {
                    ["type"] = "http",
                    ["url"] = lease.Uri.AbsoluteUri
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

    private List<Mcps.MemoryMcpManager.McpLease> Leases { get; } = [];
    private void DisposeLeases()
    {
        foreach (Mcps.MemoryMcpManager.McpLease lease in Leases)
        {
            lease.Dispose();
        }
        Leases.Clear();
    }

}
