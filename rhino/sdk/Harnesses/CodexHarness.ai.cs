using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

using Rhino.AI.Models;

namespace Rhino.AI;

internal sealed class CodexHarness(PlugIns.PlugInToken token) : Harness(token)
{

    private static readonly string[] DisabledFeatures = ["shell_tool", "unified_exec", "multi_agent", "goals",
        "view_image", "sleep_tool", "apps", "tool_suggest", "remote_plugin", "browser_use", "computer_use"];

    public override async IAsyncEnumerable<ITurn> StreamLoopAsync(Agent agent, IEnumerable<ITurn> start, [EnumeratorCancellation] CancellationToken token)
    {
        if (agent.Model is not CodexDesktopModel model) yield break;

        MessageTurn latest = start.OfType<MessageTurn>().Last(m => m.Role == RoleType.User);
        if (latest.Content.FirstOrDefault(c => c is not TextContent and not ImageContent) is IMessageContent unsupported)
            throw new NotSupportedException($"The Codex harness cannot send {unsupported.GetType().Name}.");

        string prompt = string.Join("\n\n", latest.Content.OfType<TextContent>().Select(t => t.Text));

        using ImagetoFile images = ImagetoFile.Write(latest.Content.OfType<ImageContent>());
        using Session session = new(this, agent, model);
        Task running = session.RunAsync(prompt, images.Paths, CliSystemPrompt(start), token);

        while (await session.Turns.WaitToReadAsync(token).ConfigureAwait(false))
        {
            while (session.Turns.TryRead(out ITurn? turn))
                yield return turn;
        }

        await running.ConfigureAwait(false);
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
            environment["CODEX_HOME"] = codexHome;

            foreach (string feature in DisabledFeatures)
            {
                arguments.Add("--disable");
                arguments.Add(feature);
            }
        }

        return new(exePath, arguments, workingDirectory, environment, reportErrorLine);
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

    private readonly record struct RpcReply(JsonNode? Result, string? Error);

    private sealed class Session : IDisposable
    {

        // Codex's default "auto" never asks about readOnlyHint tools, so Rhino's Ask and argument rules would not run for them.
        private const string AskRhinoEveryCall = "prompt";

        private const string BuiltInSource = "Codex";

        private static ToolParameter[] CommandParameters { get; } =
        [
            new("command", "The shell command Codex wants to run", ToolArgType.String, false),
            new("cwd", "The folder the command runs in", ToolArgType.FilePath, false),
            new("reason", "Why Codex is asking", ToolArgType.String, false),
        ];

        private static ToolParameter[] FileChangeParameters { get; } =
        [
            new("changes", "The files Codex wants to change, with a diff for each", ToolArgType.Array, true),
            new("reason", "Why Codex is asking", ToolArgType.String, false),
            new("grantRoot", "A folder Codex wants write access to for the rest of the session", ToolArgType.FilePath, false),
        ];

        private CodexHarness Owner { get; }
        private Agent Agent { get; }
        private CodexDesktopModel Model { get; }
        private ChildProcess Process { get; }

        private Channel<ITurn> Output { get; } = Channel.CreateUnbounded<ITurn>();
        public ChannelReader<ITurn> Turns => Output.Reader;

        private ConcurrentDictionary<long, TaskCompletionSource<RpcReply>> Pending { get; } = new();
        private SemaphoreSlim WriteGate { get; } = new(1, 1);
        private TaskCompletionSource<ITurn> TurnEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Dictionary<string, Mcp> Servers { get; } = new(StringComparer.OrdinalIgnoreCase);
        private ConcurrentDictionary<string, JsonNode> FileChanges { get; } = new();
        private List<global::Rhino.AI.Mcps.MemoryMcpManager.McpLease> Leases { get; } = [];
        private CodexStreamParser Parser { get; }

        private CancellationToken RunToken { get; set; }
        private string? ThreadId { get; set; }
        private long LastRequestId;

        public Session(CodexHarness owner, Agent agent, CodexDesktopModel model)
        {
            Owner = owner;
            Agent = agent;
            Model = model;
            Parser = new(owner, Servers);

            Process = NewAppServer(
                model.ExePath ?? throw new FileNotFoundException("Codex CLI not found."),
                owner.Config.CurrentWorkingDirectory,
                agent.UsesLocalSettings ? null : CodexDesktopModel.IsolatedCodexHome,
                owner.RaiseStandardErrorReceived);
        }

        public async Task RunAsync(string prompt, IReadOnlyList<string> imagePaths, string instructions, CancellationToken token)
        {
            RunToken = token;
            try
            {
                Process.Start();
                _ = ReadLoopAsync();

                await CallAsync("initialize", new JsonObject { ["clientInfo"] = ClientInfo() }, token).ConfigureAwait(false);
                await SendAsync(new JsonObject { ["method"] = "initialized" }).ConfigureAwait(false);

                if (!await IsSignedInAsync(token).ConfigureAwait(false)) return;

                ThreadId = await OpenThreadAsync(instructions, token).ConfigureAwait(false);
                if (ThreadId is null) return;

                await CallAsync("turn/start", TurnParams(ThreadId, prompt, imagePaths), token).ConfigureAwait(false);

                Write(await WithCancellation(TurnEnded.Task, token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or CodexCallException)
            {
                Write(new TurnEnd(StopReason.Error, WithErrorTail(ex.Message)));
            }
            finally
            {
                Output.Writer.TryComplete();
            }
        }

        private async Task<bool> IsSignedInAsync(CancellationToken token)
        {
            JsonNode? account = await CallAsync("account/read", new JsonObject(), token).ConfigureAwait(false);
            if (CodexSignIn.ReadAccount(account) != CliAuthState.SignedOut) return true;

            Write(new TurnEnd(StopReason.UnAuthenticated));
            return false;
        }

        private async Task<string?> OpenThreadAsync(string instructions, CancellationToken token)
        {
            JsonObject parameters = ThreadParams(instructions);
            Guid sessionId = Agent.Config.SessionId;

            if (sessionId == Guid.Empty)
            {
                JsonNode? started = await CallAsync("thread/start", parameters, token).ConfigureAwait(false);
                string? id = started?["thread"]?["id"]?.GetValue<string>();
                if (Guid.TryParse(id, out Guid threadId)) Agent.Config.SessionId = threadId;
                return id;
            }

            parameters["threadId"] = sessionId.ToString();
            RpcReply resumed = await RequestAsync("thread/resume", parameters, token).ConfigureAwait(false);
            if (resumed.Error is string error)
            {
                Write(new TurnEnd(ResumeFailure(error), $"thread/resume: {error}"));
                return null;
            }

            return resumed.Result?["thread"]?["id"]?.GetValue<string>() ?? sessionId.ToString();
        }

        private JsonObject ThreadParams(string instructions)
        {
            JsonObject parameters = new() { ["cwd"] = Owner.Config.CurrentWorkingDirectory };

            if (!ModelDefinition.IsDefault(Model.Name) && !string.IsNullOrEmpty(Model.Name))
                parameters["model"] = Model.Name;

            if (!Agent.UsesLocalSettings)
            {
                parameters["approvalPolicy"] = "on-request";
                parameters["developerInstructions"] = instructions;
                parameters["sandbox"] = "read-only";
                parameters["config"] = new JsonObject
                {
                    ["mcp_servers"] = McpServers(),
                    ["web_search"] = "disabled",
                };
            }

            return parameters;
        }

        private JsonObject TurnParams(string threadId, string prompt, IReadOnlyList<string> imagePaths)
        {
            JsonArray input = new(new JsonObject { ["type"] = "text", ["text"] = prompt });
            foreach (string path in imagePaths)
                input.Add(new JsonObject { ["type"] = "localImage", ["path"] = path });

            JsonObject parameters = new() { ["threadId"] = threadId, ["input"] = input };

            if (Agent.Definition?.ExplicitEffort is string effort)
                parameters["effort"] = effort;

            return parameters;
        }

        private JsonObject McpServers()
        {
            JsonObject servers = new();
            foreach (Mcp mcp in Owner.Mcps.Values)
            {
                if (!mcp.Enabled) continue;

                string[] denied = DeniedTools(mcp.Name);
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
                    MemoryMcp memory => Lease(memory),
                    _ => null,
                };
                if (server is null) continue;

                server["startup_timeout_sec"] = (long)McpTimeouts.Startup.TotalSeconds;
                server["tool_timeout_sec"] = (long)McpTimeouts.ToolCall.TotalSeconds;
                server["disabled_tools"] = new JsonArray([.. denied.Select(tool => (JsonNode?)JsonValue.Create(tool))]);

                string name = ServerName(mcp.Name);
                Servers[name] = mcp;
                servers[name] = server;
            }

            return servers;
        }

        private string[] DeniedTools(string mcpName)
            => [.. AIInstances.Preferences.Permissions.ToolsDeniedForAnyArguments(mcpName)
                .Concat(Agent.Definition?.Permissions.ToolsDeniedForAnyArguments(mcpName) ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase)];

        // A leased in-memory MCP already runs Rhino's permission chain per call, so letting Codex ask too would prompt twice.
        private JsonObject Lease(MemoryMcp mcp)
        {
            global::Rhino.AI.Mcps.MemoryMcpManager.McpLease lease = global::Rhino.AI.Mcps.MemoryMcpManager.RegisterMemoryMcp(Agent, Owner, mcp);
            Leases.Add(lease);
            return new JsonObject { ["url"] = lease.Uri.AbsoluteUri, ["default_tools_approval_mode"] = "approve" };
        }

        private static string ServerName(string mcpName)
            => new(mcpName.Select(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-' ? c : '_').ToArray());

        private async Task ReadLoopAsync()
        {
            try
            {
                string? line;
                while ((line = await Process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (line.Length == 0) continue;

                    try
                    {
                        if (JsonNode.Parse(line) is JsonObject message) Dispatch(message);
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                    {
                        Owner.RaiseUnreadableOutput(line, ex);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally
            {
                string reason = WithErrorTail("codex app-server stopped before the turn finished.");
                foreach (long id in Pending.Keys)
                {
                    if (Pending.TryRemove(id, out TaskCompletionSource<RpcReply>? waiter))
                        waiter.TrySetResult(new RpcReply(null, reason));
                }

                TurnEnded.TrySetResult(new TurnEnd(StopReason.Error, reason));
            }
        }

        private void Dispatch(JsonObject message)
        {
            JsonNode? id = message["id"];

            if (message["method"]?.GetValue<string>() is not string method)
            {
                if (id is JsonValue value && value.TryGetValue(out long requestId) && Pending.TryRemove(requestId, out TaskCompletionSource<RpcReply>? waiter))
                    waiter.TrySetResult(new RpcReply(message["result"], message["error"] is JsonNode error ? ErrorText(error) : null));
                return;
            }

            JsonObject parameters = message["params"] as JsonObject ?? new JsonObject();

            if (id is not null)
            {
                _ = AnswerAsync(id.DeepClone(), method, parameters);
                return;
            }

            OnNotification(method, parameters);
        }

        private void OnNotification(string method, JsonObject parameters)
        {
            TrackFileChange(method, parameters);

            foreach (ITurn turn in Parser.Parse(method, parameters))
            {
                if (turn is TurnEnd end)
                    TurnEnded.TrySetResult(end);
                else
                    Write(turn);
            }
        }

        private async Task AnswerAsync(JsonNode id, string method, JsonObject parameters)
        {
            JsonObject reply = new() { ["id"] = id };
            try
            {
                JsonNode? result = method switch
                {
                    "mcpServer/elicitation/request" => await ElicitationAsync(parameters).ConfigureAwait(false),
                    "item/commandExecution/requestApproval" => CommandDecision(await BuiltInGrantAsync("commandExecution", CommandParameters, InputOf(parameters, CommandParameters)).ConfigureAwait(false), parameters),
                    "item/fileChange/requestApproval" => FileChangeDecision(await FileChangeGrantAsync(parameters).ConfigureAwait(false)),
                    _ => null,
                };

                if (result is null)
                    reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Rhino does not handle {method}." };
                else
                    reply["result"] = result;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
            }

            try
            {
                await SendAsync(reply).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        private async Task<JsonNode> ElicitationAsync(JsonObject parameters)
        {
            JsonNode? meta = parameters["_meta"];
            bool isToolApproval = meta?["codex_approval_kind"]?.GetValue<string>() == "mcp_tool_call";

            PermissionReply grant = isToolApproval
                ? await ToolGrantAsync(parameters["serverName"]?.GetValue<string>(), meta?["tool_name"]?.GetValue<string>(), meta?["tool_params"]).ConfigureAwait(false)
                : PermissionReply.Denied;

            return ElicitationReply(grant, meta, Agent.UsesLocalSettings);
        }

        private async Task<PermissionReply> ToolGrantAsync(string? serverName, string? toolName, JsonNode? toolParams)
        {
            if (serverName is null || toolName is null) return PermissionReply.Denied;

            Mcp? mcp = Servers.GetValueOrDefault(serverName);
            string mcpName = mcp?.Name ?? serverName;

            if (!Agent.UsesLocalSettings)
            {
                List<IToolArg> args = [.. ToolArgs.FromJson(mcp?.Tools.GetValueOrDefault(toolName), toolParams)];
                Permissability permission = PermissionSet.ResolvePermissionChain(Agent.Definition, mcpName, toolName, args);
                if (permission == Permissability.Deny) return PermissionReply.Denied;
                if (permission != Permissability.Ask) return PermissionReply.Once;
            }

            // With nobody to ask, Rhino's own MCPs keep their allow, but a server from the user's own settings is refused.
            if (Owner.AskUser is null) return mcp is not null ? PermissionReply.Once : PermissionReply.Denied;

            ToolParameter[] declared = await DeclaredParametersAsync(serverName, toolName).ConfigureAwait(false) ?? [];
            PermissionRequest request = new(Agent, mcpName, toolName, Array.ConvertAll(declared, arg => arg.Name), ToolArgs.FromJson(declared, toolParams));
            Owner.RaiseBeforeAskUserPermission(request);
            await Owner.AskUser.Invoke(request, RunToken).ConfigureAwait(false);
            return request.Grant;
        }

        private void TrackFileChange(string method, JsonObject parameters)
        {
            switch (method)
            {
                case "item/started" when parameters["item"] is JsonObject item && item["type"]?.GetValue<string>() == "fileChange":
                    if (item["id"]?.GetValue<string>() is string startedId && item["changes"] is JsonNode started)
                        FileChanges[startedId] = started.DeepClone();
                    break;

                case "item/fileChange/patchUpdated":
                    if (parameters["itemId"]?.GetValue<string>() is string updatedId && parameters["changes"] is JsonNode updated)
                        FileChanges[updatedId] = updated.DeepClone();
                    break;

                case "item/completed" when parameters["item"] is JsonObject completed && completed["id"]?.GetValue<string>() is string completedId:
                    FileChanges.TryRemove(completedId, out _);
                    break;
            }
        }

        private Task<PermissionReply> FileChangeGrantAsync(JsonObject parameters)
        {
            // The approval names only its item, and without that item's diff the user would be approving a write they cannot see.
            if (parameters["itemId"]?.GetValue<string>() is not string itemId || !FileChanges.TryGetValue(itemId, out JsonNode? changes))
                return Task.FromResult(PermissionReply.Denied);

            JsonObject input = InputOf(parameters, FileChangeParameters);
            input["changes"] = changes.DeepClone();
            return BuiltInGrantAsync("fileChange", FileChangeParameters, input);
        }

        private async Task<PermissionReply> BuiltInGrantAsync(string toolName, ToolParameter[] declared, JsonObject input)
        {
            if (!Agent.UsesLocalSettings || Owner.AskUser is null) return PermissionReply.Denied;

            IReadOnlyList<IToolArg> args = ToolArgs.FromJson(declared, input);
            PermissionRequest request = new(Agent, BuiltInSource, toolName, Array.ConvertAll(declared, arg => arg.Name), args);
            Owner.RaiseBeforeAskUserPermission(request);
            await Owner.AskUser.Invoke(request, RunToken).ConfigureAwait(false);
            return request.Grant;
        }

        private static JsonObject InputOf(JsonObject parameters, ToolParameter[] declared)
        {
            JsonObject input = new();
            foreach (ToolParameter parameter in declared)
                input[parameter.Name] = parameters[parameter.Name]?.DeepClone();
            return input;
        }

        // Codex already runs the server, so its tool list saves Rhino starting a second copy just to read the schema.
        private async Task<ToolParameter[]?> DeclaredParametersAsync(string serverName, string toolName)
        {
            JsonNode? cursor = null;
            do
            {
                JsonObject parameters = new() { ["threadId"] = ThreadId };
                if (cursor is not null) parameters["cursor"] = cursor.DeepClone();

                JsonNode? page = await CallAsync("mcpServerStatus/list", parameters, RunToken).ConfigureAwait(false);
                foreach (JsonNode? server in page?["data"] as JsonArray ?? [])
                {
                    if (server?["name"]?.GetValue<string>() == serverName)
                        return ToolSchema.ParseParameters(server["tools"]?[toolName]?["inputSchema"]);
                }

                cursor = page?["nextCursor"];
            }
            while (cursor is not null);

            return null;
        }

        private static string ErrorText(JsonNode error)
            => error["message"]?.GetValue<string>() ?? error.ToJsonString();

        private async Task<JsonNode?> CallAsync(string method, JsonObject parameters, CancellationToken token)
        {
            RpcReply reply = await RequestAsync(method, parameters, token).ConfigureAwait(false);
            if (reply.Error is string error) throw new CodexCallException($"{method}: {error}");
            return reply.Result;
        }

        private async Task<RpcReply> RequestAsync(string method, JsonObject parameters, CancellationToken token)
        {
            long id = Interlocked.Increment(ref LastRequestId);
            TaskCompletionSource<RpcReply> waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Pending[id] = waiter;

            await SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
            return await WithCancellation(waiter.Task, token).ConfigureAwait(false);
        }

        private async Task SendAsync(JsonObject message)
        {
            string line = message.ToJsonString();
            await WriteGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await Process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
                await Process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                WriteGate.Release();
            }
        }

        private static async Task<T> WithCancellation<T>(Task<T> task, CancellationToken token)
        {
            TaskCompletionSource<T> cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetCanceled(token));
            Task<T> first = await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
            return await first.ConfigureAwait(false);
        }

        private void Write(ITurn turn) => Output.Writer.TryWrite(turn);

        private string WithErrorTail(string message)
            => Process.ErrorTail is string tail ? $"{message}\n{tail}" : message;

        public void Dispose()
        {
            Process.Dispose();
            WriteGate.Dispose();

            foreach (global::Rhino.AI.Mcps.MemoryMcpManager.McpLease lease in Leases)
                lease.Dispose();
            Leases.Clear();
        }

    }

    private sealed class CodexCallException(string message) : Exception(message);

}
