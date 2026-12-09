using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Collections.Concurrent;

using Rhino.AI.Models;

namespace Rhino.AI;

// codex app-server's JSON-RPC: a process's first turn opens the thread, and every turn after it only sends turn/start.
internal sealed class CodexProtocol : ICliProtocol
{

    private const string BuiltInSource = "Codex";

    private const string StoppedEarly = "codex app-server stopped before the turn finished.";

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

    private CliSession Session { get; }

    private string ExePath { get; }

    private JsonObject ThreadParams { get; }

    private IReadOnlyDictionary<string, Mcp> Servers { get; }

    private CodexStreamParser Parser { get; }

    private ConcurrentDictionary<long, TaskCompletionSource<RpcReply>> Pending { get; } = new();

    private SemaphoreSlim WriteGate { get; } = new(1, 1);

    private ConcurrentDictionary<string, JsonNode> FileChanges { get; } = new();

    private object Gate { get; } = new();

    private string? ThreadId { get; set; }

    private string? StartedTurn { get; set; }

    private long LastRequestId;

    public CodexProtocol(CodexHarness owner, CliSession session, string exePath, JsonObject threadParams, IReadOnlyDictionary<string, Mcp> servers)
    {
        Owner = owner;
        Session = session;
        ExePath = exePath;
        ThreadParams = threadParams;
        Servers = servers;
        Parser = new CodexStreamParser(owner, servers);
    }

    private string? CurrentTurnId { get { lock (Gate) return StartedTurn; } }

    public async Task SendAsync(CliTurn turn, string prompt, IReadOnlyList<string> imagePaths, string? effort)
    {
        lock (Gate)
            StartedTurn = null;

        try
        {
            if (ThreadId is null && await OpenThreadAsync(turn).ConfigureAwait(false) is TurnEnd refused)
            {
                turn.Finish(refused);
                Session.Release();
                return;
            }

            JsonNode? started = await CallAsync("turn/start", TurnParams(prompt, imagePaths, effort), turn.Token).ConfigureAwait(false);
            NoteTurnId(started?["turn"]?["id"]?.GetValue<string>());
        }
        catch (CodexCallException ex)
        {
            turn.Finish(new TurnEnd(StopReason.Error, WithErrorTail(ex.Message)));
            Session.Release();
        }
    }

    public async Task InterruptAsync(CliTurn turn)
    {
        if (ThreadId is not string threadId || CurrentTurnId is not string turnId) return;

        await RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = threadId, ["turnId"] = turnId }, CancellationToken.None).ConfigureAwait(false);
    }

    public void OnLine(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is JsonObject message) Dispatch(message);
        }
        catch (Exception ex)
        {
            Owner.RaiseUnreadableOutput(line, ex);
        }
    }

    public string OnExited(int? exitCode, string? errorTail)
    {
        foreach (long id in Pending.Keys)
        {
            if (Pending.TryRemove(id, out TaskCompletionSource<RpcReply>? waiter))
                waiter.TrySetResult(new RpcReply(null, StoppedEarly));
        }

        return errorTail is string tail ? $"{StoppedEarly}\n{tail}" : StoppedEarly;
    }

    // An unreadable userAgent is let through rather than blocking a Codex that may be fine.
    internal static string? TooOld(string? userAgent, string exePath)
        => CodexVersion.FromUserAgent(userAgent) is Version version && version < CodexVersion.Minimum
            ? string.Format("Codex found at {0} is outdated. Update or remove this search path.", exePath)
            : null;

    private async Task<TurnEnd?> OpenThreadAsync(CliTurn turn)
    {
        JsonNode? initialized = await CallAsync("initialize", new JsonObject { ["clientInfo"] = CodexHarness.ClientInfo() }, turn.Token).ConfigureAwait(false);
        if (TooOld(initialized?["userAgent"]?.GetValue<string>(), ExePath) is string tooOld) return new TurnEnd(StopReason.Error, tooOld);

        await SendAsync(new JsonObject { ["method"] = "initialized" }).ConfigureAwait(false);

        JsonNode? account = await CallAsync("account/read", new JsonObject(), turn.Token).ConfigureAwait(false);
        if (CodexSignIn.ReadAccount(account) == CliAuthState.SignedOut) return new TurnEnd(StopReason.UnAuthenticated);

        JsonObject parameters = ThreadParams.DeepClone().AsObject();
        Guid sessionId = turn.Agent.Config.SessionId;

        if (sessionId == Guid.Empty)
        {
            JsonNode? opened = await CallAsync("thread/start", parameters, turn.Token).ConfigureAwait(false);
            if (opened?["thread"]?["id"]?.GetValue<string>() is not string id)
                return new TurnEnd(StopReason.Error, "thread/start: Codex did not name the new thread.");

            if (Guid.TryParse(id, out Guid threadId))
            {
                turn.Agent.Config.SessionId = threadId;
                Session.ConversationId = threadId;
            }

            ThreadId = id;
            return null;
        }

        parameters["threadId"] = sessionId.ToString();
        RpcReply resumed = await RequestAsync("thread/resume", parameters, turn.Token).ConfigureAwait(false);
        if (resumed.Error is string error) return new TurnEnd(CodexHarness.ResumeFailure(error), $"thread/resume: {error}");

        ThreadId = resumed.Result?["thread"]?["id"]?.GetValue<string>() ?? sessionId.ToString();
        return null;
    }

    private JsonObject TurnParams(string prompt, IReadOnlyList<string> imagePaths, string? effort)
    {
        JsonArray input = new(new JsonObject { ["type"] = "text", ["text"] = prompt });
        foreach (string path in imagePaths)
            input.Add(new JsonObject { ["type"] = "localImage", ["path"] = path });

        JsonObject parameters = new() { ["threadId"] = ThreadId, ["input"] = input };

        if (effort is not null)
            parameters["effort"] = effort;

        return parameters;
    }

    private void NoteTurnId(string? turnId)
    {
        if (turnId is null) return;

        lock (Gate)
            StartedTurn = turnId;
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

        if (method == "turn/started")
            NoteTurnId(parameters["turn"]?["id"]?.GetValue<string>());

        // The first turn on a newly loaded thread repeats the last usage of a turn already counted, tagged with that turn's id.
        if (method == "thread/tokenUsage/updated" && parameters["turnId"]?.GetValue<string>() is string usageTurnId && usageTurnId != CurrentTurnId)
            return;

        IReadOnlyList<ITurn> parsed = Parser.Parse(method, parameters);
        if (parsed.Count == 0) return;

        if (Session.Turn is CliTurn { HasEnded: false } turn)
        {
            foreach (ITurn produced in parsed)
                turn.Deliver(produced);
            return;
        }

        List<RateLimitTurn> limits = [.. parsed.OfType<RateLimitTurn>()];
        if (limits.Count > 0)
            Owner.RaisePlanUsageRead(limits);
    }

    private async Task AnswerAsync(JsonNode id, string method, JsonObject parameters)
    {
        JsonObject reply = new() { ["id"] = id };
        try
        {
            if (Session.Turn is not CliTurn turn)
                reply["error"] = Failure(-32601, "Rhino is not running a turn.");
            else if (await DecideAsync(turn, method, parameters).ConfigureAwait(false) is JsonNode result)
                reply["result"] = result;
            else
                reply["error"] = Failure(-32601, $"Rhino does not handle {method}.");
        }
        catch (Exception ex)
        {
            reply["error"] = Failure(-32603, ex.Message);
        }

        try
        {
            await SendAsync(reply).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SdkTrace.Caught("Answering a Codex request", ex);
        }
    }

    private static JsonObject Failure(int code, string message) => new() { ["code"] = code, ["message"] = message };

    private async Task<JsonNode?> DecideAsync(CliTurn turn, string method, JsonObject parameters) => method switch
    {
        "mcpServer/elicitation/request" => await ElicitationAsync(turn, parameters).ConfigureAwait(false),
        "item/commandExecution/requestApproval" => CodexHarness.CommandDecision(await BuiltInGrantAsync(turn, "commandExecution", CommandParameters, InputOf(parameters, CommandParameters)).ConfigureAwait(false), parameters),
        "item/fileChange/requestApproval" => CodexHarness.FileChangeDecision(await FileChangeGrantAsync(turn, parameters).ConfigureAwait(false)),
        _ => null,
    };

    private async Task<JsonNode> ElicitationAsync(CliTurn turn, JsonObject parameters)
    {
        JsonNode? meta = parameters["_meta"];
        bool isToolApproval = meta?["codex_approval_kind"]?.GetValue<string>() == "mcp_tool_call";

        PermissionReply grant = isToolApproval
            ? await ToolGrantAsync(turn, parameters["serverName"]?.GetValue<string>(), meta?["tool_name"]?.GetValue<string>(), meta?["tool_params"]).ConfigureAwait(false)
            : PermissionReply.Denied;

        return CodexHarness.ElicitationReply(grant, meta, turn.Agent.UsesLocalSettings);
    }

    private async Task<PermissionReply> ToolGrantAsync(CliTurn turn, string? serverName, string? toolName, JsonNode? toolParams)
    {
        if (serverName is null || toolName is null) return PermissionReply.Denied;

        Agent agent = turn.Agent;
        Mcp? mcp = Servers.GetValueOrDefault(serverName);
        string mcpName = mcp?.Name ?? serverName;

        if (!agent.UsesLocalSettings)
        {
            List<IToolArg> args = [.. ToolArgs.FromJson(mcp?.Tools.GetValueOrDefault(toolName), toolParams)];
            Permissability permission = PermissionSet.ResolvePermissionChain(agent.Definition, mcpName, toolName, args);
            if (permission == Permissability.Deny) return PermissionReply.Denied;
            if (permission != Permissability.Ask) return PermissionReply.Once;
        }

        // With nobody to ask, Rhino's own MCPs keep their allow, but a server from the user's own settings is refused.
        if (Owner.AskUser is null) return mcp is not null ? PermissionReply.Once : PermissionReply.Denied;

        ToolParameter[] declared = await DeclaredParametersAsync(serverName, toolName, turn.Token).ConfigureAwait(false) ?? [];
        PermissionRequest request = new(agent, mcpName, toolName, Array.ConvertAll(declared, arg => arg.Name), ToolArgs.FromJson(declared, toolParams));
        Owner.RaiseBeforeAskUserPermission(request);
        await Owner.AskUser.Invoke(request, turn.Token).ConfigureAwait(false);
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

    private Task<PermissionReply> FileChangeGrantAsync(CliTurn turn, JsonObject parameters)
    {
        // The approval names only its item, and without that item's diff the user would be approving a write they cannot see.
        if (parameters["itemId"]?.GetValue<string>() is not string itemId || !FileChanges.TryGetValue(itemId, out JsonNode? changes))
            return Task.FromResult(PermissionReply.Denied);

        JsonObject input = InputOf(parameters, FileChangeParameters);
        input["changes"] = changes.DeepClone();
        return BuiltInGrantAsync(turn, "fileChange", FileChangeParameters, input);
    }

    private async Task<PermissionReply> BuiltInGrantAsync(CliTurn turn, string toolName, ToolParameter[] declared, JsonObject input)
    {
        if (!turn.Agent.UsesLocalSettings || Owner.AskUser is null) return PermissionReply.Denied;

        IReadOnlyList<IToolArg> args = ToolArgs.FromJson(declared, input);
        PermissionRequest request = new(turn.Agent, BuiltInSource, toolName, Array.ConvertAll(declared, arg => arg.Name), args);
        Owner.RaiseBeforeAskUserPermission(request);
        await Owner.AskUser.Invoke(request, turn.Token).ConfigureAwait(false);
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
    private async Task<ToolParameter[]?> DeclaredParametersAsync(string serverName, string toolName, CancellationToken token)
    {
        JsonNode? cursor = null;
        do
        {
            JsonObject parameters = new() { ["threadId"] = ThreadId };
            if (cursor is not null) parameters["cursor"] = cursor.DeepClone();

            JsonNode? page = await CallAsync("mcpServerStatus/list", parameters, token).ConfigureAwait(false);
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

        try
        {
            await SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
            return await WithCancellation(waiter.Task, token).ConfigureAwait(false);
        }
        finally
        {
            Pending.TryRemove(id, out _);
        }
    }

    private async Task SendAsync(JsonObject message)
    {
        string line = message.ToJsonString();
        await WriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Session.Input.WriteLineAsync(line).ConfigureAwait(false);
            await Session.Input.FlushAsync().ConfigureAwait(false);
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

    private string WithErrorTail(string message)
        => Session.ErrorTail is string tail ? $"{message}\n{tail}" : message;

    private readonly record struct RpcReply(JsonNode? Result, string? Error);

    private sealed class CodexCallException(string message) : Exception(message);

}
