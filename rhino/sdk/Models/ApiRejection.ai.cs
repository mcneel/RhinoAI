using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Rhino.AI.Models;

internal static class ApiRejection
{
    private const int TooManyRequests = 429;

    private const int ServiceUnavailable = 503;

    private const int AnthropicOverloaded = 529;

    private const string GoogleRetryInfoType = "type.googleapis.com/google.rpc.RetryInfo";

    public static async Task<HttpRequestException> ReadAsync(string vendor, HttpResponseMessage response, CancellationToken token)
    {
        string body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        JsonNode? error = Error(body);
        string reason = Text(error is JsonObject details ? details["message"] : error) ?? (body.Length > 500 ? body[..500] : body);

        int status = (int)response.StatusCode;
        TimeSpan? delay = RetryDelay(response.Headers, error);

        return status switch
        {
            TooManyRequests when delay is TimeSpan retryAfter => new RateLimitedException(vendor, retryAfter, reason),
            ServiceUnavailable or AnthropicOverloaded => new OverloadedException(vendor, status, delay, reason),
            _ => new HttpRequestException($"{vendor} rejected the request ({status}): {reason}"),
        };
    }

    private static TimeSpan? RetryDelay(HttpResponseHeaders headers, JsonNode? error)
        => headers.RetryAfter?.Delta ?? GoogleRetryInfoDelay(error);

    private static TimeSpan? GoogleRetryInfoDelay(JsonNode? error)
    {
        if ((error as JsonObject)?["details"] is not JsonArray details)
            return null;

        foreach (JsonNode? detail in details)
        {
            if (detail is JsonObject info && Text(info["@type"]) == GoogleRetryInfoType)
                return Duration(Text(info["retryDelay"]));
        }

        return null;
    }

    private static TimeSpan? Duration(string? text)
        => text is { Length: > 1 } && text.EndsWith("s", StringComparison.Ordinal)
            && double.TryParse(text[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static JsonNode? Error(string body)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is JsonArray { Count: > 0 } googleOpenAiCompatibleWrapper)
            root = googleOpenAiCompatibleWrapper[0];

        return (root as JsonObject)?["error"];
    }

    private static string? Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
