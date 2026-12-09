using System;
using System.Text;
using System.Text.Json.Nodes;
using System.Collections.Generic;

namespace Rhino.AI.Models;

internal static class MessageParts
{

    // Vendors don't promise a separator between two text parts, and a fenced attachment glued to the text before it breaks the fence.
    public static IReadOnlyList<JsonObject> Map(string vendor, IEnumerable<IMessageContent> content, Func<string, JsonObject> text, Func<ImageContent, JsonObject> image)
    {
        List<JsonObject> parts = [];
        StringBuilder pending = new();

        void FlushText()
        {
            if (pending.Length == 0)
                return;

            parts.Add(text(pending.ToString()));
            pending.Clear();
        }

        foreach (IMessageContent part in content)
        {
            switch (part)
            {
                case TextContent { Text.Length: 0 }:
                    break;

                case TextContent words:
                    if (pending.Length > 0)
                        pending.Append("\n\n");

                    pending.Append(words.Text);
                    break;

                case ImageContent picture:
                    FlushText();
                    parts.Add(image(picture));
                    break;

                default:
                    throw new NotSupportedException($"{vendor} cannot be sent {part.GetType().Name}.");
            }
        }

        FlushText();
        return parts;
    }

    public static bool IsTextOnly(IEnumerable<IMessageContent> content)
    {
        foreach (IMessageContent part in content)
        {
            if (part is not TextContent)
                return false;
        }

        return true;
    }

    public static IReadOnlyList<IMessageContent> ToolResultContent(ToolResultTurn result)
    {
        List<IMessageContent> content = [new TextContent(result.Data)];
        foreach (IMessageContent part in result.Return.Content)
        {
            if (part is ImageContent image)
                content.Add(image);
        }

        return content;
    }

    public static string DataUrl(ImageContent image) => $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Bytes)}";

}
