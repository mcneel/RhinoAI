using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Collections.Generic;

using Rhino.AI.Mcps;
using Rhino.AI.Models;

namespace Rhino.AI;

internal sealed class AntigravityProtocol : ICliProtocol
{

    private const string BuiltInSource = "Antigravity";

    private const string StoppedEarly = "agy acp stopped before the turn finished.";

    private const string StillWaiting = "Still waiting for Antigravity. It may be retrying a request to Google, which it does without saying so.";

    private static TimeSpan SilenceLimit { get; } = TimeSpan.FromSeconds(20);

    private const int AuthenticationRequired = -32000;

    private const int SessionNotFound = -32002;

    private AntigravityHarness Owner { get; }

    private CliSession Session { get; }

    private AntigravityLaunch Launch { get; }

    private AcpConnection Connection { get; }

    private AntigravityUpdateParser Parser { get; }

    // ACP has no signal for a retry, and agy's release notes say it hides them, so a long silence is all there is to go on.
    private SilenceWatch Silence { get; }

    private object Gate { get; } = new();

    private CliTurn? Prompting { get; set; }

    private string? SessionId { get; set; }

    public AntigravityProtocol(AntigravityHarness owner, CliSession session, AntigravityLaunch launch)
    {
        Owner = owner;
        Session = session;
        Launch = launch;
        Connection = new AcpConnection(session.Input, OnNotification, OnRequestAsync);
        Parser = new AntigravityUpdateParser(owner, launch.Servers);
        Silence = new SilenceWatch(SilenceLimit, () => owner.RaiseNotice(StillWaiting));
    }

    public async Task SendAsync(CliTurn turn, JsonArray prompt)
    {
        if (SessionId is null && await OpenAsync(turn).ConfigureAwait(false) is TurnEnd refused)
        {
            turn.Finish(refused);
            Session.Release();
            return;
        }

        lock (Gate)
            Prompting = turn;

        turn.Deliver(new TurnStart());
        Silence.Begin();
        JsonObject parameters = new() { ["sessionId"] = SessionId, ["prompt"] = prompt };
        _ = FinishAsync(turn, Connection.RequestAsync("session/prompt", parameters, CancellationToken.None));
    }

    public Task InterruptAsync(CliTurn turn)
        => SessionId is string sessionId
            ? Connection.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = sessionId })
            : Task.CompletedTask;

    public void OnLine(string line)
    {
        try
        {
            Connection.OnLine(line);
        }
        catch (Exception ex)
        {
            Owner.RaiseUnreadableOutput(line, ex);
        }
    }

    public string OnExited(int? exitCode, string? errorTail)
    {
        string reason = WithErrorTail(StoppedEarly, errorTail);
        Connection.Close(reason);
        return reason;
    }

    private async Task<TurnEnd?> OpenAsync(CliTurn turn)
    {
        AcpReply greeted = await Connection.RequestAsync("initialize", AcpHandshake.Hello(), turn.Token).ConfigureAwait(false);
        if (greeted is AcpReply.Failed unready) return EndOf(unready);

        Guid resumed = turn.Agent.Config.SessionId;
        JsonNode? hello = greeted is AcpReply.Succeeded greeting ? greeting.Result : null;
        if (Missing(hello, Launch, isResuming: resumed != Guid.Empty) is string missing)
            return new TurnEnd(StopReason.Error, $"This Antigravity CLI does not support {missing}, which Rhino needs. Run \"agy update\", then try again.");

        JsonObject parameters = Launch.SessionParams.DeepClone().AsObject();
        if (resumed != Guid.Empty)
            parameters["sessionId"] = resumed.ToString();

        AcpReply opened = await Connection.RequestAsync(resumed == Guid.Empty ? "session/new" : "session/load", parameters, turn.Token).ConfigureAwait(false);
        if (opened is AcpReply.Failed unopened) return EndOf(unopened);

        if (resumed == Guid.Empty)
        {
            string? named = opened is AcpReply.Succeeded { Result: JsonNode result } ? result["sessionId"]?.GetValue<string>() : null;
            if (!Guid.TryParse(named, out Guid created))
                return new TurnEnd(StopReason.Error, "Antigravity did not name the new session.");

            turn.Agent.Config.SessionId = created;
            Session.ConversationId = created;
            resumed = created;
        }

        foreach (KeyValuePair<string, string> option in Launch.Options)
        {
            JsonObject choice = new() { ["sessionId"] = resumed.ToString(), ["configId"] = option.Key, ["value"] = option.Value };
            if (await Connection.RequestAsync("session/set_config_option", choice, turn.Token).ConfigureAwait(false) is AcpReply.Failed rejected)
                return EndOf(rejected);
        }

        SessionId = resumed.ToString();
        return null;
    }

    internal static string? Missing(JsonNode? hello, AntigravityLaunch launch, bool isResuming)
    {
        bool needsHttpMcp = launch.Servers.Values.Any(server => server is HttpMcp or MemoryMcp);
        if (AcpHandshake.Missing(hello, isResuming, needsHttpMcp) is string missing) return missing;

        bool needsSystemPrompt = launch.SessionParams["_meta"]?["antigravity"]?["systemPrompt"] is not null;
        JsonNode? extensions = hello?["agentCapabilities"]?["_meta"]?["antigravity"];
        return needsSystemPrompt && !AcpHandshake.IsOffered(extensions?["systemPrompt"]?["append"]) ? "added instructions" : null;
    }

    private async Task FinishAsync(CliTurn turn, Task<AcpReply> prompted)
    {
        IReadOnlyList<ITurn> last;
        try
        {
            AcpReply reply = await prompted.ConfigureAwait(false);
            lock (Gate)
            {
                Prompting = null;
                last = reply switch
                {
                    AcpReply.Succeeded succeeded => Parser.Finish(succeeded.Result),
                    AcpReply.Failed failed => Parser.Abandon(EndOf(failed)),
                    _ => throw new InvalidOperationException($"{reply.GetType().Name} is not a known reply."),
                };
            }
        }
        catch (Exception ex)
        {
            last = [new TurnEnd(StopReason.Error, WithErrorTail(ex.Message, Session.ErrorTail))];
        }

        Silence.End();
        foreach (ITurn produced in last)
            turn.Deliver(produced);
    }

    // session/load replays the whole conversation as updates, so only those that answer a prompt count.
    private void OnNotification(string method, JsonObject parameters)
    {
        if (method != "session/update" || parameters["update"] is not JsonObject update) return;

        if (update["sessionUpdate"]?.GetValue<string>() == "notice")
        {
            if (AcpHandshake.NoticeText(update) is string notice) Owner.RaiseNotice(notice);
            return;
        }

        lock (Gate)
        {
            if (Prompting is not CliTurn turn) return;

            foreach (ITurn produced in Parser.Parse(update))
                turn.Deliver(produced);

            if (Parser.IsToolRunning)
                Silence.Pause();
            else
                Silence.Restart();
        }
    }

    private async Task<JsonNode?> OnRequestAsync(string method, JsonObject parameters)
    {
        if (method != "session/request_permission") return null;

        PermissionReply grant = PermissionReply.Denied;
        try
        {
            if (Session.Turn is CliTurn turn)
                grant = await GrantAsync(turn, parameters["toolCall"]).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }

        return Answer(grant, parameters["options"] as JsonArray);
    }

    internal static JsonObject Answer(PermissionReply grant, JsonArray? options)
    {
        string[] kinds = grant switch
        {
            PermissionReply.Always => ["allow_always", "allow_once"],
            PermissionReply.Once => ["allow_once"],
            _ => ["reject_once", "reject_always"],
        };

        foreach (string kind in kinds)
        {
            JsonNode? option = options?.FirstOrDefault(offered => offered?["kind"]?.GetValue<string>() == kind);
            if (option?["optionId"]?.GetValue<string>() is string optionId)
                return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId } };
        }

        return Cancelled();
    }

    private static JsonObject Cancelled() => new() { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };

    private Task<PermissionReply> GrantAsync(CliTurn turn, JsonNode? toolCall)
    {
        if (AntigravityMcpCall.Read(toolCall) is not AntigravityMcpCall call)
        {
            string? builtIn = toolCall?["name"]?.GetValue<string>();
            bool isImageTool = builtIn == AntigravityHome.ImageTool;
            if (isImageTool && ImageRefusal(toolCall?["rawInput"]) is string refusal)
            {
                Owner.RaiseNotice(refusal);
                return Task.FromResult(PermissionReply.Denied);
            }

            if (turn.Agent.UsesLocalSettings && builtIn is not null)
                return AskAsync(turn, BuiltInSource, builtIn, [], toolCall?["rawInput"], isRhinos: false);

            if (IsSchemaRead(toolCall) || (isImageTool && IsFromConversation(toolCall?["rawInput"], turn.Agent.Config.SessionId)))
                return Task.FromResult(PermissionReply.Once);

            return isImageTool
                ? AskAsync(turn, BuiltInSource, AntigravityHome.ImageTool, [], toolCall?["rawInput"], isRhinos: false)
                : Task.FromResult(PermissionReply.Denied);
        }

        Mcp? mcp = Launch.Servers.GetValueOrDefault(call.Server);
        if (mcp is MemoryMcp) return Task.FromResult(PermissionReply.Once);

        string mcpName = mcp?.Name ?? call.Server;
        ToolParameter[] declared = [];
        if (!turn.Agent.UsesLocalSettings)
        {
            declared = AntigravityHome.SavedParameters(call.Server, call.Tool);
            Permissability permission = PermissionSet.ResolvePermissionChain(turn.Agent.Definition, mcpName, call.Tool, [.. ToolArgs.FromJson(declared, call.Arguments)]);
            if (permission == Permissability.Deny) return Task.FromResult(PermissionReply.Denied);
            if (permission != Permissability.Ask) return Task.FromResult(PermissionReply.Once);
        }

        return AskAsync(turn, mcpName, call.Tool, declared, call.Arguments, isRhinos: mcp is not null);
    }

    internal static bool IsSchemaRead(JsonNode? toolCall)
        => toolCall?["name"]?.GetValue<string>() == "read_file"
            && toolCall["rawInput"]?["Path"]?.GetValue<string>() is string path
            && AntigravityHome.IsToolSchema(path);

    /// <summary>Says why an image request is blocked, or null when every file it would upload is a real picture.</summary>
    internal static string? ImageRefusal(JsonNode? input)
    {
        if (SourcePictures(input) is not IReadOnlyList<string> pictures)
            return "Blocked an image request from Antigravity because Rhino could not tell which files it would send to Google.";

        return pictures.FirstOrDefault(picture => !ImageFile.IsImage(picture)) is string refused
            ? $"Blocked Antigravity from sending {refused} to Google because it is not a PNG, JPEG, GIF or WebP picture."
            : null;
    }

    internal static bool IsFromConversation(JsonNode? input, Guid sessionId)
        => SourcePictures(input)?.All(picture => AntigravityHome.IsFromConversation(sessionId, picture)) == true;

    private static IReadOnlyList<string>? SourcePictures(JsonNode? input)
    {
        if (input is not JsonObject request) return null;
        if (request["ImagePaths"] is not JsonNode listed) return [];
        if (listed is not JsonArray paths) return null;

        List<string> pictures = new(paths.Count);
        foreach (JsonNode? path in paths)
        {
            if (path is not JsonValue value || !value.TryGetValue(out string? picture)) return null;
            pictures.Add(picture);
        }

        return pictures;
    }

    private async Task<PermissionReply> AskAsync(CliTurn turn, string source, string toolName, ToolParameter[] declared, JsonNode? input, bool isRhinos)
    {
        if (Owner.AskUser is null) return isRhinos ? PermissionReply.Once : PermissionReply.Denied;

        IReadOnlyList<IToolArg> args = ToolArgs.FromJson(declared, input);
        string[] declaredOrSupplied = [.. declared.Select(arg => arg.Name).Union(args.Select(arg => arg.Name))];
        PermissionRequest request = new(turn.Agent, source, toolName, declaredOrSupplied, args);
        Owner.RaiseBeforeAskUserPermission(request);
        await Owner.AskUser.Invoke(request, turn.Token).ConfigureAwait(false);
        return request.Grant;
    }

    private TurnEnd EndOf(AcpReply.Failed failed) => failed.Code switch
    {
        AuthenticationRequired => new TurnEnd(StopReason.UnAuthenticated),
        SessionNotFound => new TurnEnd(StopReason.InvalidSession, failed.Message),
        _ => new TurnEnd(StopReason.Error, WithErrorTail(failed.Message, Session.ErrorTail)),
    };

    private static string WithErrorTail(string message, string? errorTail)
        => errorTail is string tail && !message.Contains(tail) ? $"{message}\n{tail}" : message;

}
