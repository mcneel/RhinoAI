using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Generic;

using Rhino.AI.Models;

namespace Rhino.AI;

internal sealed class CodexStreamParser(Harness harness, IReadOnlyDictionary<string, Mcp> servers)
{

    public IReadOnlyList<ITurn> Parse(string method, JsonObject parameters) => method switch
    {
        "turn/started" => [new TurnStart()],
        "item/started" => One(parameters["item"] is JsonObject started ? ToolCallTurn(started) : null),
        "item/completed" => One(parameters["item"] is JsonObject completed ? CompletedTurn(completed) : null),
        "thread/tokenUsage/updated" => One(UsageOf(parameters["tokenUsage"]?["last"])),
        "account/rateLimits/updated" => RateLimitTurns(parameters["rateLimits"]),
        "mcpServer/startupStatus/updated" => One(McpStartupFailureOf(parameters)),
        "error" => [new MessageTurn(ErrorText(parameters["error"]) ?? "Codex reported an error.", RoleType.System)],
        "warning" => One(parameters["message"]?.GetValue<string>() is string warning ? new MessageTurn(warning, RoleType.System) : null),
        "turn/completed" => [TurnEndOf(parameters["turn"])],
        _ => [],
    };

    private static IReadOnlyList<ITurn> One(ITurn? turn) => turn is null ? [] : [turn];

    private MessageTurn? McpStartupFailureOf(JsonObject status)
    {
        if (status["status"]?.GetValue<string>() != "failed") return null;

        string text = status["error"]?.GetValue<string>()
            ?? $"MCP server {McpNameOf(status["name"]?.GetValue<string>())} failed to start.";
        return new MessageTurn(text, RoleType.System);
    }

    private string McpNameOf(string? server)
        => server is not null && servers.TryGetValue(server, out Mcp? mcp) ? mcp.Name : server ?? string.Empty;

    private ToolTurn? ToolCallTurn(JsonObject item)
    {
        if (item["type"]?.GetValue<string>() != "mcpToolCall") return null;
        if (item["id"]?.GetValue<string>() is not string id) return null;
        if (item["tool"]?.GetValue<string>() is not string tool) return null;

        string name = ToolSchema.WireName(McpNameOf(item["server"]?.GetValue<string>()), tool);
        return new ToolTurn(id, name, ToolArgs.FromJson(harness, name, item["arguments"]));
    }

    private ITurn? CompletedTurn(JsonObject item) => item["type"]?.GetValue<string>() switch
    {
        "agentMessage" => item["text"]?.GetValue<string>() is string text ? new MessageTurn(text, RoleType.Assistant) : null,
        "mcpToolCall" => ToolResultTurnOf(item),
        "reasoning" => ThinkingTurnOf(item),
        _ => null,
    };

    private ToolResultTurn? ToolResultTurnOf(JsonObject item)
    {
        if (item["id"]?.GetValue<string>() is not string id) return null;
        if (item["tool"]?.GetValue<string>() is not string tool) return null;

        string name = ToolSchema.WireName(McpNameOf(item["server"]?.GetValue<string>()), tool);

        List<string> texts = [];
        if (item["result"]?["content"] is JsonArray content)
        {
            foreach (JsonNode? block in content)
            {
                if (block?["type"]?.GetValue<string>() == "text" && block["text"]?.GetValue<string>() is string text)
                    texts.Add(text);
            }
        }

        string message = string.Join("\n", texts);
        string? error = item["error"]?["message"]?.GetValue<string>();
        bool failed = error is not null || item["status"]?.GetValue<string>() == "failed";

        ToolReturn toolReturn = failed
            ? new ToolReturn(error ?? message, ToolResult.Failure, null)
            : ToolReturn.Success(message);

        return new ToolResultTurn(id, name, toolReturn);
    }

    private static ThinkingTurn? ThinkingTurnOf(JsonObject item)
    {
        List<string> parts = [];
        foreach (string key in new[] { "summary", "content" })
        {
            if (item[key] is not JsonArray entries) continue;
            foreach (JsonNode? entry in entries)
            {
                string? part = entry switch
                {
                    JsonValue value when value.TryGetValue(out string? raw) => raw,
                    JsonObject obj => obj["text"]?.GetValue<string>(),
                    _ => null,
                };
                if (!string.IsNullOrEmpty(part)) parts.Add(part!);
            }
        }

        return parts.Count == 0 ? null : new ThinkingTurn(string.Join("\n", parts));
    }

    // Codex reports once per model request, and "last" is that request alone; "total" spans the whole thread.
    private static UsageTurn? UsageOf(JsonNode? last) => last is null ? null
        : new UsageTurn((int)(Long(last["inputTokens"]) ?? 0), (int)(Long(last["outputTokens"]) ?? 0));

    private static TurnEnd TurnEndOf(JsonNode? turn) => turn?["status"]?.GetValue<string>() switch
    {
        "completed" => new TurnEnd(StopReason.EndTurn),
        "interrupted" => new TurnEnd(StopReason.Cancelled),
        _ => new TurnEnd(StopReason.Error, ErrorText(turn?["error"]) ?? "Codex turn failed."),
    };

    private static string? ErrorText(JsonNode? error)
    {
        if (error?["message"]?.GetValue<string>() is not string message) return null;

        string text = UpstreamMessage(message) ?? message;
        return error["additionalDetails"]?.GetValue<string>() is string details ? $"{text} ({details})" : text;
    }

    // Codex passes an API error body through as the message, so the readable text is one level down.
    private static string? UpstreamMessage(string message)
    {
        if (!message.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;

        try
        {
            return JsonNode.Parse(message) is JsonObject body
                && body["error"] is JsonObject error
                && error["message"] is JsonValue inner
                && inner.TryGetValue(out string? text) ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<ITurn> RateLimitTurns(JsonNode? limits)
    {
        if (limits is null) return [];

        JsonNode?[] windows = [limits["primary"], limits["secondary"]];
        int fullest = windows.Max(window => UsedPercent(window) ?? 0);
        bool isReached = limits["rateLimitReachedType"]?.GetValue<string>() is not null;

        List<ITurn> turns = new(windows.Length);
        foreach (JsonNode? window in windows)
        {
            if (window is null || UsedPercent(window) is not int used) continue;

            long? minutes = Long(window["windowDurationMins"]);
            long? resetsAt = Long(window["resetsAt"]);

            // Codex names the kind of limit reached, not the window, so the fullest window carries it.
            turns.Add(new RateLimitTurn(
                minutes is long length ? TimeSpan.FromMinutes(length) : null,
                scope: null,
                used,
                limitReached: isReached && used == fullest,
                resetsAt is long seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null));
        }

        if (isReached && turns.Count == 0)
            turns.Add(new RateLimitTurn(window: null, scope: null, usedPercent: null, limitReached: true, resetsAt: null));

        return turns;
    }

    private static int? UsedPercent(JsonNode? window) => Long(window?["usedPercent"]) is long used ? (int)used : null;

    private static long? Long(JsonNode? node)
        => node is JsonValue value && value.TryGetValue(out double number) ? (long)number : null;

}
