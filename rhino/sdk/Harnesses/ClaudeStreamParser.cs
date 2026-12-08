using System;
using System.Text.Json;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Collections.Generic;

using Rhino.AI.Models;

namespace Rhino.AI;

internal sealed class ClaudeStreamParser(Harness harness, Guid launchedSessionId, Action<Guid> onSessionStarted, Action<ClaudePermissionAsk>? onPermissionAsked = null)
{

    private Dictionary<string, string> ToolNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    private string? ApiErrorCode { get; set; }

    public IReadOnlyList<ITurn> Parse(string line)
    {
        if (line.Length == 0) return [];

        try
        {
            JsonNode? node = JsonNode.Parse(line);
            return node?["type"]?.GetValue<string>() switch
            {
                "user" => ParseUser(node),
                "system" => ParseSystem(node),
                "result" => ParseResult(node),
                "assistant" => ParseAssistant(node),
                "control_request" => ParseControlRequest(node),
                "rate_limit_event" => ParseRateLimit(node),

                _ => [],
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            harness.RaiseUnreadableOutput(line, ex);
            return [];
        }
    }

    private static DateTime? GetTimestamp(JsonNode node)
    {
        string? timestamp = node["timestamp"]?.GetValue<string>();
        if (!DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime parsed)) return null;
        return parsed;
    }

    private List<ITurn> ParseUser(JsonNode node)
    {
        if (node["message"]?["content"] is not JsonArray contents) return [];

        DateTime? timestamp = GetTimestamp(node);

        List<ITurn> turns = new(contents.Count);
        foreach (JsonNode? content in contents)
        {
            if (content?["type"]?.ToString() is "tool_result" && GetToolResultTurn(content, timestamp) is ToolResultTurn turn)
                turns.Add(turn);
        }

        return turns;
    }

    private ToolResultTurn? GetToolResultTurn(JsonNode content, DateTime? timestamp)
    {
        string? id = content["tool_use_id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id)) return null;

        string? message = content["content"] switch
        {
            JsonArray blocks => TextBlocks(blocks),
            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),

            _ => null,
        };
        if (message is null) return null;

        ToolNames.TryGetValue(id, out string? toolName);
        ToolNames.Remove(id);

        ToolReturn toolReturn = content["is_error"]?.GetValue<bool>() == true
            ? new ToolReturn(message, ToolResult.Failure, null)
            : ToolReturn.Success(message);

        return new ToolResultTurn(id, toolName ?? "err", toolReturn, timestamp);
    }

    private static string TextBlocks(JsonArray blocks)
    {
        List<string> texts = [];
        foreach (JsonNode? block in blocks)
        {
            if (block?["type"]?.GetValue<string>() != "text") continue;
            if (block["text"]?.GetValue<string>() is string text) texts.Add(text);
        }

        return string.Join("\n", texts);
    }

    private List<ITurn> ParseSystem(JsonNode node)
    {
        if (string.Equals(node["subtype"]?.GetValue<string>(), "init", StringComparison.OrdinalIgnoreCase))
            onSessionStarted(Guid.TryParse(node["session_id"]?.GetValue<string>(), out Guid reported) ? reported : launchedSessionId);

        return [];
    }

    private List<ITurn> ParseControlRequest(JsonNode node)
    {
        JsonNode? request = node["request"];
        if (request?["subtype"]?.GetValue<string>() == "can_use_tool" && node["request_id"]?.GetValue<string>() is string requestId)
        {
            onPermissionAsked?.Invoke(new ClaudePermissionAsk(
                requestId,
                request["mcp_server"]?["name"]?.GetValue<string>(),
                request["tool_name"]?.GetValue<string>(),
                request["input"],
                request["permission_suggestions"] as JsonArray));
        }

        return [];
    }

    private List<ITurn> ParseResult(JsonNode node)
    {
        TimeSpan? duration = node["duration_ms"]?.GetValue<double>() is double ms ? TimeSpan.FromMilliseconds(ms) : null;
        UsageTurn? usage = GetUsage(node);
        string? subtype = node["subtype"]?.GetValue<string>();

        List<string> errors = [];
        if (node["errors"] is JsonArray jsonArr)
        {
            foreach (JsonNode? jItem in jsonArr)
            {
                if (jItem?.GetValue<string>() is not string err) continue;
                errors.Add(err);
            }
        }

        if (IsInterrupted(node))
            return Ending(usage, new TurnEnd(StopReason.Cancelled, duration: duration));

        // stop_reason belongs to the model's last reply, so a run the CLI cut short (turn limit, budget) still reads "tool_use".
        if (node["is_error"]?.GetValue<bool>() == true)
        {
            string? result = node["result"]?.GetValue<string>();
            string failure = !string.IsNullOrEmpty(result) ? result
                : errors.Count > 0 ? string.Join("\n", errors)
                : $"Claude stopped early ({subtype}).";

            StopReason failureReason = errors.Exists(IsMissingSession) ? StopReason.InvalidSession : FailureReason(node);
            return Ending(usage, new TurnEnd(failureReason, failure, duration: duration));
        }

        bool isAborted = subtype is not null && subtype != "success";

        StopReason reason = isAborted ? StopReason.Error : node["stop_reason"]?.GetValue<string>().ToLowerInvariant() switch
        {
            "end_turn" => StopReason.EndTurn,
            "tool_use" => StopReason.ToolUse,
            "max_tokens" => StopReason.MaxTokens,
            "refusal" => StopReason.Refusal,
            "error" => StopReason.Error,
            null when errors.Count == 0 => StopReason.EndTurn,
            null => StopReason.Error,

            _ => StopReason.Other
        };

        string? message = errors.Count > 0 ? string.Join("\n", errors)
            : isAborted ? $"Claude stopped early ({subtype})."
            : null;

        return Ending(usage, new TurnEnd(reason, message, duration: duration));
    }

    private static List<ITurn> Ending(UsageTurn? usage, TurnEnd end) => usage is null ? [end] : [usage, end];

    // An interrupt control request ends the turn as aborted_streaming or aborted_tools, depending on what it stopped.
    private static bool IsInterrupted(JsonNode result)
        => result["terminal_reason"]?.GetValue<string>() is string reason && reason.StartsWith("aborted", StringComparison.Ordinal);

    private static TimeSpan FiveHours { get; } = TimeSpan.FromHours(5);

    private static TimeSpan OneWeek { get; } = TimeSpan.FromDays(7);

    // An "allowed" event arrives every turn and carries no percentage; the percentages come from /usage instead.
    private static List<ITurn> ParseRateLimit(JsonNode node)
    {
        JsonNode? info = node["rate_limit_info"];
        if (info?["status"]?.GetValue<string>() != "rejected") return [];

        string? type = info["rateLimitType"]?.GetValue<string>();
        DateTimeOffset? resetsAt = Number(info["resetsAt"]) is double seconds ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null;

        return [new RateLimitTurn(LimitTypeWindow(type), LimitTypeScope(type), usedPercent: null, limitReached: true, resetsAt)];
    }

    private static TimeSpan? LimitTypeWindow(string? rateLimitType) => rateLimitType switch
    {
        "five_hour" => FiveHours,
        "seven_day" or "seven_day_opus" or "seven_day_sonnet" => OneWeek,
        _ => null,
    };

    private static string? LimitTypeScope(string? rateLimitType) => rateLimitType switch
    {
        "seven_day_opus" => "Opus",
        "seven_day_sonnet" => "Sonnet",
        _ => null,
    };

    private static List<ITurn> ParseUsageReport(JsonNode report)
    {
        if (report["rate_limits"]?["limits"] is not JsonArray limits) return [];

        List<ITurn> turns = new(limits.Count);
        foreach (JsonNode? limit in limits)
        {
            if (limit is null || Number(limit["percent"]) is not double percent) continue;

            JsonNode? scope = limit["scope"];
            int used = (int)Math.Round(percent);

            turns.Add(new RateLimitTurn(
                GroupWindow(limit["group"]?.GetValue<string>()),
                scope?["model"]?["display_name"]?.GetValue<string>() ?? scope?["surface"]?["display_name"]?.GetValue<string>(),
                used,
                limitReached: used >= 100,
                IsoTime(limit["resets_at"]?.GetValue<string>())));
        }

        return turns;
    }

    private static TimeSpan? GroupWindow(string? group) => group switch
    {
        "session" => FiveHours,
        "weekly" => OneWeek,
        _ => null,
    };

    private static DateTimeOffset? IsoTime(string? text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsed) ? parsed : null;

    private static double? Number(JsonNode? node)
        => node is JsonValue value && value.TryGetValue(out double number) ? number : null;

    // A failed --resume has no error code, only this text.
    private static bool IsMissingSession(string error) => error.StartsWith("No conversation found with session ID", StringComparison.Ordinal);

    // The error code rides on the CLI's synthetic assistant message; the result line after it only says is_error.
    private StopReason FailureReason(JsonNode result) => (ApiErrorCode, result["api_error"]?.GetValue<string>()) switch
    {
        (_, "usage_limit_reached") => StopReason.UsageLimit,
        ("authentication_failed", _) => StopReason.UnAuthenticated,
        _ => StopReason.Error,
    };

    private static UsageTurn? GetUsage(JsonNode node)
    {
        if (node["usage"] is not JsonNode usage) return null;

        int input = (usage["input_tokens"]?.GetValue<int>() ?? 0)
            + (usage["cache_creation_input_tokens"]?.GetValue<int>() ?? 0)
            + (usage["cache_read_input_tokens"]?.GetValue<int>() ?? 0);

        return new UsageTurn(input, usage["output_tokens"]?.GetValue<int>() ?? 0);
    }

    private List<ITurn> ParseAssistant(JsonNode node)
    {
        bool isApiError = node["is_api_error_message"]?.GetValue<bool>() == true;
        ApiErrorCode = isApiError ? node["error"]?.GetValue<string>() : null;
        if (isApiError) return [];

        // The /usage text repeats these numbers in English, so only the structured copy is kept.
        if (node["usage_report"] is JsonNode report) return ParseUsageReport(report);

        if (node["message"]?["content"] is not JsonArray contents) return [];

        DateTime? timestamp = GetTimestamp(node);

        List<ITurn> turns = new(contents.Count);
        foreach (JsonNode? content in contents)
        {
            ITurn? turn = content?["type"]?.ToString() switch
            {
                "tool_use" => GetToolTurn(content, timestamp),
                "thinking" => GetThinking(content, timestamp),
                "text" => GetText(content, timestamp),

                _ => null,
            };

            if (turn is not null) turns.Add(turn);
        }

        return turns;
    }

    private static MessageTurn? GetText(JsonNode content, DateTime? timestamp)
    {
        string? text = content["text"]?.GetValue<string>();
        if (string.IsNullOrEmpty(text)) return null;
        return new MessageTurn(text, RoleType.Assistant, timestamp);
    }

    private static ThinkingTurn? GetThinking(JsonNode content, DateTime? timestamp)
    {
        string? thinking = content["thinking"]?.GetValue<string>();
        if (string.IsNullOrEmpty(thinking)) return null;
        return new ThinkingTurn(thinking, timestamp: timestamp);
    }

    private ToolTurn? GetToolTurn(JsonNode content, DateTime? timestamp)
    {
        string? id = content["id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id)) return null;

        string? name = content["name"]?.GetValue<string>();
        if (string.IsNullOrEmpty(name)) return null;

        ToolNames[id] = name;
        return new ToolTurn(id, name, ToolArgs.FromJson(harness, name, content["input"]), timestamp: timestamp);
    }

}
