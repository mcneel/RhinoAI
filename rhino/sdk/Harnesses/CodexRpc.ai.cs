using System;
using System.Text.Json;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Text.Json.Nodes;

namespace Rhino.AI;

internal static class CodexRpc
{
    private const long InitializeId = 1;

    public static async Task<bool> InitializeAsync(Process codex)
    {
        JsonObject? reply = await CallAsync(codex, InitializeId, "initialize", new JsonObject { ["clientInfo"] = CodexHarness.ClientInfo() }).ConfigureAwait(false);
        if (reply is null || reply["error"] is not null) return false;

        await SendAsync(codex, new JsonObject { ["method"] = "initialized" }).ConfigureAwait(false);
        return true;
    }

    public static async Task<JsonObject?> CallAsync(Process codex, long id, string method, JsonObject parameters)
    {
        await SendAsync(codex, new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
        return await NextAsync(codex, message => message["method"] is null && message["id"] is JsonValue reply && reply.TryGetValue(out long replyId) && replyId == id).ConfigureAwait(false);
    }

    public static async Task<JsonObject?> NextAsync(Process codex, Func<JsonObject, bool> isWanted)
    {
        string? line;
        while ((line = await codex.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
        {
            if (Parse(line) is not JsonObject message) continue;

            if (message["id"] is JsonNode requestId && message["method"] is not null)
            {
                await SendAsync(codex, new JsonObject
                {
                    ["id"] = requestId.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Rhino is not running a turn." },
                }).ConfigureAwait(false);
                continue;
            }

            if (isWanted(message)) return message;
        }

        return null;
    }

    private static async Task SendAsync(Process codex, JsonObject message)
    {
        await codex.StandardInput.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
        await codex.StandardInput.FlushAsync().ConfigureAwait(false);
    }

    private static JsonNode? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
