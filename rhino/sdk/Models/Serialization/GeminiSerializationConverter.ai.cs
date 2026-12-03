using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net.Http;
using System.Collections.Generic;

namespace Rhino.AI.Models;

internal sealed class GeminiSerializationConverter(string vendor = "Google") : ITurnConverter
{

    public string Vendor { get; } = vendor;

    public JsonObject ToRequest(RequestSettings settings, Harness harness, IEnumerable<ITurn> turns)
    {
        if (settings.Effort is string effort)
            throw new NotSupportedException($"{Vendor}'s generateContent protocol takes no effort, but '{effort}' was requested.");

        StringBuilder system = new();
        JsonArray contents = [];
        JsonArray? parts = null;
        RoleType role = RoleType.System;

        foreach (ITurn turn in turns)
        {
            if (turn is SystemTurn prompt)
            {
                if (system.Length > 0)
                    system.Append("\n\n");

                system.Append(prompt.Prompt);
                continue;
            }

            IReadOnlyList<JsonObject> turnParts = ToParts(turn);
            if (turnParts.Count == 0)
                continue;

            if (parts is null || turn.Role != role)
            {
                parts = [];
                contents.Add(new JsonObject { ["role"] = RoleName(turn.Role), ["parts"] = parts });
                role = turn.Role;
            }

            foreach (JsonObject part in turnParts)
                parts.Add(part);
        }

        JsonObject body = new()
        {
            ["contents"] = contents,
            ["generationConfig"] = new JsonObject
            {
                ["maxOutputTokens"] = settings.MaxOutputTokens,
                ["thinkingConfig"] = new JsonObject { ["includeThoughts"] = true },
            },
        };

        if (system.Length > 0)
            body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system.ToString() }) };

        JsonArray declarations = Declarations(harness);
        if (declarations.Count > 0)
            body["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });

        return body;
    }

    public IReadOnlyList<ITurn> FromResponse(Harness harness, JsonNode response)
    {
        if (response is not JsonObject payload)
            throw new JsonException("Gemini returned something other than a response object.");

        if ((payload["candidates"] as JsonArray)?[0] is not JsonObject candidate)
            throw new JsonException("Gemini returned no candidates.");

        List<ITurn> turns = [];
        foreach (JsonNode? node in candidate["content"]?["parts"] as JsonArray ?? [])
        {
            if (node is JsonObject part && ToTurn(harness, part) is ITurn turn)
                turns.Add(turn);
        }

        if (payload["usageMetadata"] is JsonObject usage)
        {
            int input = (int?)usage["promptTokenCount"] ?? 0;
            // Output is everything beyond the prompt, so thinking counts whether or not candidatesTokenCount includes it.
            turns.Add(new UsageTurn(input, ((int?)usage["totalTokenCount"] ?? input) - input));
        }

        turns.Add(new TurnEnd(Stop((string?)candidate["finishReason"])));

        return turns;
    }

    public JsonNode Merge(IEnumerable<JsonNode> events)
    {
        JsonArray parts = [];
        string? finish = null;
        string? blocked = null;
        JsonNode? usage = null;

        foreach (JsonNode chunk in events)
        {
            if (chunk["error"] is JsonNode error)
                throw new HttpRequestException($"{Vendor} failed mid-reply: {error.ToJsonString()}");

            if (chunk["usageMetadata"] is JsonObject reported)
                usage = reported;

            blocked = (string?)chunk["promptFeedback"]?["blockReason"] ?? blocked;

            if (chunk["candidates"] is not JsonArray { Count: > 0 } candidates || candidates[0] is not JsonObject candidate)
                continue;

            finish = (string?)candidate["finishReason"] ?? finish;

            foreach (JsonNode? node in candidate["content"]?["parts"] as JsonArray ?? [])
            {
                if (node is JsonObject part)
                    AddPart(parts, part);
            }
        }

        if (finish is null)
        {
            throw new HttpRequestException(blocked is null
                ? $"{Vendor} ended the stream before the reply finished."
                : $"{Vendor} blocked the prompt ({blocked}).");
        }

        return new JsonObject
        {
            ["candidates"] = new JsonArray(new JsonObject
            {
                ["content"] = new JsonObject { ["role"] = "model", ["parts"] = parts },
                ["finishReason"] = finish,
            }),
            ["usageMetadata"] = usage?.DeepClone(),
        };
    }

    // Assumes a signature ends the text it arrives with: Google's docs don't say how streaming splits a signed part.
    private static void AddPart(JsonArray parts, JsonObject part)
    {
        if (parts.Count > 0 && parts[parts.Count - 1] is JsonObject last && Continues(last, part))
        {
            last["text"] = (string?)last["text"] + (string?)part["text"];
            if (part["thoughtSignature"] is JsonNode signature)
                last["thoughtSignature"] = signature.DeepClone();
            return;
        }

        if ((string?)part["text"] == string.Empty && part["thoughtSignature"] is null)
            return;

        parts.Add(part.DeepClone());
    }

    private static bool Continues(JsonObject last, JsonObject part)
        => last["text"] is not null && part["text"] is not null
        && last["thoughtSignature"] is null
        && IsThought(last) == IsThought(part);

    private static bool IsThought(JsonObject part) => (bool?)part["thought"] == true;

    private IReadOnlyList<JsonObject> ToParts(ITurn turn) => turn switch
    {
        MessageTurn { Role: RoleType.System } => [],
        MessageTurn message => MessageParts.Map(Vendor, message.Content, TextPart, ImagePart),
        ContextTurn context => [TextPart(ContextMarker.Mark(context))],
        ThinkingTurn thinking => [ToThought(thinking)],
        ToolTurn tool => [ToCall(tool)],
        ToolResultTurn result => [ToResponse(result)],
        _ => [],
    };

    private static JsonObject TextPart(string text) => new() { ["text"] = text };

    private static JsonObject ImagePart(ImageContent image) => new()
    {
        ["inlineData"] = new JsonObject
        {
            ["mimeType"] = image.MediaType,
            ["data"] = Convert.ToBase64String(image.Bytes),
        },
    };

    private static JsonObject ToResponse(ToolResultTurn result)
    {
        JsonObject response = new()
        {
            ["id"] = result.Id,
            ["name"] = result.Name,
            ["response"] = new JsonObject { ["result"] = result.Data },
        };

        JsonArray images = [];
        foreach (IMessageContent part in result.Return.Content)
        {
            if (part is ImageContent image)
                images.Add(ImagePart(image));
        }

        if (images.Count > 0)
            response["parts"] = images;

        return new JsonObject { ["functionResponse"] = response };
    }

    private JsonObject ToThought(ThinkingTurn thinking)
    {
        JsonObject part = new() { ["text"] = thinking.Data, ["thought"] = true };
        Sign(part, thinking.Signature);
        return part;
    }

    private JsonObject ToCall(ToolTurn tool)
    {
        JsonObject part = new()
        {
            ["functionCall"] = new JsonObject
            {
                ["id"] = tool.Id,
                ["name"] = tool.Name,
                ["args"] = ToolArgs.ToJson(tool.Args),
            },
        };

        // Gemini 3 rejects a replayed call whose thought signature is missing, so it rides along on the part.
        Sign(part, tool.Signature);
        return part;
    }

    private void Sign(JsonObject part, ThoughtSignature? signature)
    {
        if (signature is not null && signature.Vendor == Vendor)
            part["thoughtSignature"] = signature.Value;
    }

    private ITurn? ToTurn(Harness harness, JsonObject part)
    {
        ThoughtSignature? signature = (string?)part["thoughtSignature"] is string value
            ? new ThoughtSignature(Vendor, null, value)
            : null;

        if (part["functionCall"] is JsonObject call)
        {
            string name = (string?)call["name"] ?? string.Empty;
            return new ToolTurn((string?)call["id"] ?? NewId(), name, ToolArgs.FromJson(harness, name, call["args"]), signature);
        }

        if ((string?)part["text"] is not string text)
            return null;

        return (bool?)part["thought"] == true
            ? new ThinkingTurn(text, signature)
            : new MessageTurn(text, RoleType.Assistant);
    }

    private static string NewId() => $"call_{Guid.NewGuid():N}";

    private static JsonArray Declarations(Harness harness)
    {
        JsonArray declarations = [];
        foreach ((Mcp mcp, ITool tool) in ToolSchema.Tools(harness))
        {
            declarations.Add(new JsonObject
            {
                ["name"] = ToolSchema.WireName(mcp.Name, tool.Name),
                ["description"] = tool.Description,
                ["parametersJsonSchema"] = ToolSchema.Parameters(tool, SchemaType),
            });
        }

        return declarations;
    }

    private static string RoleName(RoleType role) => role switch
    {
        RoleType.User => "user",
        RoleType.Assistant => "model",
        
        _ => throw new InvalidOperationException($"A {role} turn does not belong in the Gemini contents."),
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

    private static StopReason Stop(string? reason) => reason switch
    {
        "STOP" => StopReason.EndTurn,
        "MAX_TOKENS" => StopReason.MaxTokens,
        "SAFETY" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" => StopReason.Refusal,
        _ => StopReason.Other,
    };

}
