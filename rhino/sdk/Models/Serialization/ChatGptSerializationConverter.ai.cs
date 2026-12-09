using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net.Http;
using System.Collections.Generic;

namespace Rhino.AI.Models;

internal sealed class ChatGptSerializationConverter(string vendor = "OpenAI") : ITurnConverter
{

    public string Vendor { get; } = vendor;

    public JsonObject ToRequest(RequestSettings settings, Harness harness, IEnumerable<ITurn> turns)
    {
        StringBuilder instructions = new();
        JsonArray input = [];

        foreach (ITurn turn in turns)
        {
            if (turn is SystemTurn prompt)
            {
                if (instructions.Length > 0)
                    instructions.Append("\n\n");

                instructions.Append(prompt.Prompt);
                continue;
            }

            if (ToItem(turn) is JsonObject item)
                input.Add(item);
        }

        JsonObject reasoning = new() { ["summary"] = "auto" };
        if (settings.Effort is string effort)
            reasoning["effort"] = effort;

        JsonObject body = new()
        {
            ["model"] = settings.Model,
            ["max_output_tokens"] = settings.MaxOutputTokens,
            ["input"] = input,
            ["reasoning"] = reasoning,
            // The transcript lives here, not on OpenAI's servers, so reasoning has to come back encrypted to be replayable.
            ["store"] = false,
            ["include"] = new JsonArray("reasoning.encrypted_content"),
            ["stream"] = settings.IsStreaming,
        };

        if (instructions.Length > 0)
            body["instructions"] = instructions.ToString();

        JsonArray declarations = Declarations(harness);
        if (declarations.Count > 0)
            body["tools"] = declarations;

        return body;
    }

    public IReadOnlyList<ITurn> FromResponse(Harness harness, JsonNode response)
    {
        if (response is not JsonObject payload)
            throw new JsonException("OpenAI returned something other than a response object.");

        List<ITurn> turns = [];
        bool calling = false;
        foreach (JsonNode? node in payload["output"] as JsonArray ?? [])
        {
            if (node is not JsonObject item || ToTurn(harness, item) is not ITurn turn)
                continue;

            calling |= turn is ToolTurn;
            turns.Add(turn);
        }

        StopReason reason = Stop((string?)payload["status"], (string?)payload["incomplete_details"]?["reason"], calling);
        if (payload["usage"] is JsonObject usage)
            turns.Add(new UsageTurn((int?)usage["input_tokens"] ?? 0, (int?)usage["output_tokens"] ?? 0));

        turns.Add(new TurnEnd(reason, Failure(payload)));

        return turns;
    }

    private static string? Failure(JsonObject payload)
        => payload["error"] is JsonObject error ? (string?)error["message"] ?? (string?)error["code"] : null;

    // The closing event carries the whole response, so the deltas before it only matter for display.
    public JsonNode Merge(IEnumerable<JsonNode> events)
    {
        foreach (JsonNode streamed in events)
        {
            switch ((string?)streamed["type"])
            {
                case "response.completed" or "response.incomplete" or "response.failed" when streamed["response"] is JsonObject response:
                    return response.DeepClone();

                case "error":
                    throw new HttpRequestException($"{Vendor} failed mid-reply: {(string?)streamed["message"] ?? streamed.ToJsonString()}");
            }
        }

        throw new HttpRequestException($"{Vendor} ended the stream before the reply finished.");
    }

    private JsonObject? ToItem(ITurn turn) => turn switch
    {
        MessageTurn { Role: RoleType.System } => null,
        MessageTurn message => new JsonObject
        {
            ["type"] = "message",
            ["role"] = RoleName(message.Role),
            ["content"] = Content(message.Content, message.Data),
        },
        ContextTurn context => new JsonObject
        {
            ["type"] = "message",
            ["role"] = RoleName(context.Role),
            ["content"] = ContextMarker.Mark(context),
        },
        ThinkingTurn thinking when Replayable(thinking.Signature) is ThoughtSignature signature => new JsonObject
        {
            ["type"] = "reasoning",
            ["id"] = signature.Id,
            ["summary"] = new JsonArray(),
            ["encrypted_content"] = signature.Value,
        },
        ToolTurn tool => new JsonObject
        {
            ["type"] = "function_call",
            ["call_id"] = tool.Id,
            ["name"] = tool.Name,
            ["arguments"] = ToolArgs.ToJson(tool.Args).ToJsonString(),
        },
        ToolResultTurn result => new JsonObject
        {
            ["type"] = "function_call_output",
            ["call_id"] = result.Id,
            ["output"] = Content(MessageParts.ToolResultContent(result), result.Data),
        },

        _ => null,
    };

    private JsonNode Content(IReadOnlyList<IMessageContent> content, string text) => MessageParts.IsTextOnly(content)
        ? JsonValue.Create(text)
        : new JsonArray([.. MessageParts.Map(Vendor, content, InputText, InputImage)]);

    private static JsonObject InputText(string text) => new() { ["type"] = "input_text", ["text"] = text };

    private static JsonObject InputImage(ImageContent image) => new() { ["type"] = "input_image", ["image_url"] = MessageParts.DataUrl(image) };

    private ThoughtSignature? Replayable(ThoughtSignature? signature)
        => signature is not null && signature.Vendor == Vendor && signature.Id is not null ? signature : null;

    private ITurn? ToTurn(Harness harness, JsonObject item) => (string?)item["type"] switch
    {
        "reasoning" => new ThinkingTurn(Join(item["summary"]), new ThoughtSignature(Vendor, (string?)item["id"], (string?)item["encrypted_content"] ?? string.Empty)),
        "message" => new MessageTurn(Join(item["content"]), RoleType.Assistant),
        "function_call" => ToolCall(harness, item),
        _ => null,
    };

    private ToolTurn ToolCall(Harness harness, JsonObject item)
    {
        string name = (string?)item["name"] ?? string.Empty;
        JsonNode? arguments = ToolArgs.Parse(Vendor, name, (string?)item["arguments"]);

        return new ToolTurn((string?)item["call_id"] ?? string.Empty, name, ToolArgs.FromJson(harness, name, arguments));
    }

    private static string Join(JsonNode? parts)
    {
        StringBuilder text = new();
        foreach (JsonNode? node in parts as JsonArray ?? [])
        {
            if (node is not JsonObject part || (string?)part["text"] is not string value)
                continue;

            if (text.Length > 0)
                text.Append('\n');

            text.Append(value);
        }

        return text.ToString();
    }

    private static JsonArray Declarations(Harness harness)
    {
        JsonArray declarations = [];
        foreach ((Mcp mcp, ITool tool) in ToolSchema.Tools(harness))
        {
            declarations.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = ToolSchema.WireName(mcp.Name, tool.Name),
                ["description"] = tool.Description,
                ["parameters"] = ToolSchema.Parameters(tool, SchemaType),
                ["strict"] = false,
            });
        }

        return declarations;
    }

    private static string RoleName(RoleType role) => role switch
    {
        RoleType.User => "user",
        RoleType.Assistant => "assistant",
        
        _ => throw new InvalidOperationException("A system turn belongs in the OpenAI instructions, not the input list."),
    };

    private static string SchemaType(ToolArgType type) => type switch
    {
        ToolArgType.String or ToolArgType.FilePath or ToolArgType.URL => "string",
        ToolArgType.Number => "number",
        ToolArgType.Integer => "integer",
        ToolArgType.Boolean => "boolean",
        ToolArgType.Array => "array",
        ToolArgType.Object => "object",
        
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Tool argument has no declared type."),
    };

    private static StopReason Stop(string? status, string? incomplete, bool calling) => status switch
    {
        "completed" when calling => StopReason.ToolUse,
        "completed" => StopReason.EndTurn,
        "incomplete" when incomplete == "max_output_tokens" => StopReason.MaxTokens,
        "incomplete" when incomplete == "content_filter" => StopReason.Refusal,
        "failed" => StopReason.Error,
        
        _ => StopReason.Other,
    };

}
