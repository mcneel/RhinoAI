using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Collections.Generic;

using Rhino.AI.Models;

namespace Rhino.AI;

// Under --permission-prompt-tool stdio the CLI blocks on stdin for each answer, so stdin stays open until the turn ends.
internal sealed class ClaudeControlChannel(Harness harness, Agent agent, StreamWriter input, CancellationToken token)
{

    private const string BuiltInSource = "Claude Code";

    private SemaphoreSlim WriteGate { get; } = new(1, 1);

    private bool IsClosed { get; set; }

    public async Task SendAsync(string line)
    {
        await WriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsClosed) return;
            await input.WriteLineAsync(line).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    public async Task CloseAsync()
    {
        await WriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsClosed) return;
            IsClosed = true;
            input.Close();
        }
        catch (IOException) { }
        finally
        {
            WriteGate.Release();
        }
    }

    public void Answer(ClaudePermissionAsk ask) => _ = AnswerAsync(ask);

    private async Task AnswerAsync(ClaudePermissionAsk ask)
    {
        JsonObject reply = new()
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = ask.RequestId,
                ["response"] = await DecideAsync(ask).ConfigureAwait(false),
            },
        };

        try
        {
            await SendAsync(reply.ToJsonString()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private async Task<JsonObject> DecideAsync(ClaudePermissionAsk ask)
    {
        try
        {
            return Reply(await GrantAsync(ask).ConfigureAwait(false), ask, agent.UsesLocalSettings);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Deny(ex.Message);
        }
    }

    internal static JsonObject Reply(PermissionReply grant, ClaudePermissionAsk ask, bool usesLocalSettings) => grant switch
    {
        PermissionReply.Once => Allow(ask),
        PermissionReply.Always when usesLocalSettings && ask.Suggestions is { Count: > 0 } suggestions => Remember(Allow(ask), suggestions),
        PermissionReply.Always => Allow(ask),
        _ => Refuse(ask),
    };

    private static JsonObject Allow(ClaudePermissionAsk ask)
        => new() { ["behavior"] = "allow", ["updatedInput"] = ask.Input?.DeepClone() ?? new JsonObject() };

    private static JsonObject Refuse(ClaudePermissionAsk ask)
    {
        ToolReturn refused = ToolReturn.Refused(ask.ToolName ?? "this tool");
        return Deny($"{refused.Message}\n\n{refused.Guidance}");
    }

    private static JsonObject Deny(string message) => new() { ["behavior"] = "deny", ["message"] = message };

    // Rhino's working folder is the open model's folder, so a localSettings rule would leave a .claude folder beside the user's .3dm.
    private static JsonObject Remember(JsonObject allow, JsonArray suggestions)
    {
        JsonArray rules = new();
        foreach (JsonNode? suggestion in suggestions)
        {
            if (suggestion?.DeepClone() is not JsonObject rule) continue;
            if (rule["destination"] is JsonValue destination && destination.TryGetValue(out string? where) && where is "localSettings" or "projectSettings")
                rule["destination"] = "userSettings";
            rules.Add(rule);
        }

        allow["updatedPermissions"] = rules;
        return allow;
    }

    private Task<PermissionReply> GrantAsync(ClaudePermissionAsk ask)
    {
        if (ask.ToolName is null) return Task.FromResult(PermissionReply.Denied);
        if (ask.ServerName is null) return GrantAsync(BuiltInSource, ask.ToolName, null, ask.Input, isRhinos: false);

        Mcp? mcp = harness.Mcps.GetValueOrDefault(ask.ServerName);
        string mcpName = mcp?.Name ?? ask.ServerName;

        string prefix = ClaudeHarness.WirePrefix(mcpName);
        if (!ask.ToolName.StartsWith(prefix, StringComparison.Ordinal)) return Task.FromResult(PermissionReply.Denied);
        string toolName = ask.ToolName[prefix.Length..];

        return GrantAsync(mcpName, toolName, mcp?.Tools.GetValueOrDefault(toolName), ask.Input, isRhinos: mcp is not null);
    }

    private async Task<PermissionReply> GrantAsync(string source, string toolName, ITool? tool, JsonNode? input, bool isRhinos)
    {
        IReadOnlyList<IToolArg> args = ToolArgs.FromJson(tool, input);

        if (!agent.UsesLocalSettings)
        {
            Permissability permission = PermissionSet.ResolvePermissionChain(agent.Definition, source, toolName, [.. args]);
            if (permission == Permissability.Deny) return PermissionReply.Denied;
            if (permission != Permissability.Ask) return PermissionReply.Once;
        }

        // With nobody to ask, Rhino's own MCPs keep their allow, but anything from the user's own setup is refused.
        if (harness.AskUser is null) return isRhinos ? PermissionReply.Once : PermissionReply.Denied;

        string[] declaredOrSupplied = tool is null ? [.. args.Select(arg => arg.Name)] : Array.ConvertAll(tool.Args, arg => arg.Name);
        PermissionRequest request = new(agent, source, toolName, declaredOrSupplied, args);
        harness.RaiseBeforeAskUserPermission(request);
        await harness.AskUser.Invoke(request, token).ConfigureAwait(false);
        return request.Grant;
    }

}

internal sealed record ClaudePermissionAsk(string RequestId, string? ServerName, string? ToolName, JsonNode? Input, JsonArray? Suggestions);
