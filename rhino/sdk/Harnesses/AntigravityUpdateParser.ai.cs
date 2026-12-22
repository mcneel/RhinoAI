using System.Text;
using System.Text.Json.Nodes;
using System.Collections.Generic;

using Rhino.AI.Models;

namespace Rhino.AI;

// Turns one prompt's session/update stream into turns. Text arrives in chunks, so it is held until something else follows it.
internal sealed class AntigravityUpdateParser(Harness harness, IReadOnlyDictionary<string, Mcp> servers)
{

    private enum Speech { Reply, Thought }

    private StringBuilder Held { get; } = new();

    private Speech HeldSpeech { get; set; }

    private string? HeldMessageId { get; set; }

    private Dictionary<string, string> OpenCalls { get; } = new();

    private HashSet<string> Running { get; } = [];

    private string LastReplyChunk { get; set; } = "";

    public bool IsToolRunning => Running.Count > 0;

    public IReadOnlyList<ITurn> Parse(JsonObject update) => update["sessionUpdate"]?.GetValue<string>() switch
    {
        "agent_message_chunk" => Hold(Speech.Reply, update),
        "agent_thought_chunk" => Hold(Speech.Thought, update),
        "tool_call" or "tool_call_update" => ToolTurns(update),
        _ => [],
    };

    public IReadOnlyList<ITurn> Finish(JsonNode? result)
    {
        TurnEnd end = EndOf(result?["stopReason"]?.GetValue<string>());
        bool isWholeMessage = Held.Length == LastReplyChunk.Length;
        if (end.Reason == StopReason.EndTurn && AntigravityFailure.Read(LastReplyChunk, isWholeMessage) is TurnEnd failure)
        {
            end = failure;
            Held.Length -= LastReplyChunk.Length;
        }

        List<ITurn> turns = [.. Release()];
        Forget();

        if (UsageOf(result?["usage"]) is UsageTurn usage) turns.Add(usage);
        turns.Add(end);
        return turns;
    }

    public IReadOnlyList<ITurn> Abandon(TurnEnd end)
    {
        IReadOnlyList<ITurn> released = Release();
        Forget();
        return [.. released, end];
    }

    private void Forget()
    {
        OpenCalls.Clear();
        Running.Clear();
    }

    private IReadOnlyList<ITurn> Hold(Speech speech, JsonObject update)
    {
        if (update["content"]?["text"]?.GetValue<string>() is not { Length: > 0 } text) return [];

        string? messageId = update["messageId"]?.GetValue<string>();
        IReadOnlyList<ITurn> released = speech == HeldSpeech && messageId == HeldMessageId ? [] : Release();

        HeldSpeech = speech;
        HeldMessageId = messageId;
        Held.Append(text);
        LastReplyChunk = speech == Speech.Reply ? text : "";
        return released;
    }

    private IReadOnlyList<ITurn> Release()
    {
        string text = Held.ToString().Trim();
        Held.Clear();
        LastReplyChunk = "";
        if (text.Length == 0) return [];

        return HeldSpeech switch
        {
            Speech.Thought => [new ThinkingTurn(text)],
            _ => [new MessageTurn(text, RoleType.Assistant)],
        };
    }

    private IReadOnlyList<ITurn> ToolTurns(JsonObject update)
    {
        if (update["toolCallId"]?.GetValue<string>() is not string id) return [];

        bool isDone = update["status"]?.GetValue<string>() is "completed" or "failed";
        if (isDone)
            Running.Remove(id);
        else
            Running.Add(id);

        if (AntigravityMcpCall.Read(update) is not AntigravityMcpCall call) return [];

        List<ITurn> turns = [];
        if (!OpenCalls.TryGetValue(id, out string? name))
        {
            string mcpName = servers.TryGetValue(call.Server, out Mcp? mcp) ? mcp.Name : call.Server;
            name = ToolSchema.WireName(mcpName, call.Tool);
            OpenCalls[id] = name;

            turns.AddRange(Release());
            turns.Add(new ToolTurn(id, name, ToolArgs.FromJson(harness, name, call.Arguments)));
        }

        if (!isDone) return turns;

        string message = ContentText(update["content"]);
        ToolReturn returned = update["status"]?.GetValue<string>() == "failed"
            ? new ToolReturn(message, ToolResult.Failure, null)
            : ToolReturn.Success(message);
        turns.Add(new ToolResultTurn(id, name, returned));
        return turns;
    }

    private static string ContentText(JsonNode? content)
    {
        List<string> texts = [];
        foreach (JsonNode? block in content as JsonArray ?? [])
        {
            if (block?["content"]?["text"] is JsonValue value && value.TryGetValue(out string? text))
                texts.Add(text);
        }

        return string.Join("\n", texts);
    }

    private static UsageTurn? UsageOf(JsonNode? usage) => usage is null ? null
        : new UsageTurn(Count(usage["inputTokens"]) + Count(usage["cachedReadTokens"]) + Count(usage["cachedWriteTokens"]), Count(usage["outputTokens"]));

    private static int Count(JsonNode? node) => node is JsonValue value && value.TryGetValue(out int count) ? count : 0;

    private static TurnEnd EndOf(string? stopReason) => stopReason switch
    {
        "end_turn" => new TurnEnd(StopReason.EndTurn),
        "cancelled" => new TurnEnd(StopReason.Cancelled),
        "max_tokens" => new TurnEnd(StopReason.MaxTokens),
        "refusal" => new TurnEnd(StopReason.Refusal),
        "max_turn_requests" => new TurnEnd(StopReason.Error, "Antigravity reached its limit of model requests for one turn. Send another message to carry on."),
        _ => new TurnEnd(StopReason.Error, $"Antigravity stopped: {stopReason ?? "no reason given"}."),
    };

}
