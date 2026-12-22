using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Collections.Concurrent;

namespace Rhino.AI;

internal sealed class AcpConnection(StreamWriter input, Action<string, JsonObject> onNotification, Func<string, JsonObject, Task<JsonNode?>> onRequest)
{

    private const int MethodNotFound = -32601;

    private const int InternalError = -32603;

    private ConcurrentDictionary<long, TaskCompletionSource<AcpReply>> Pending { get; } = new();

    private SemaphoreSlim WriteGate { get; } = new(1, 1);

    private long LastRequestId;

    private volatile string? ClosedReason;

    public void OnLine(string line)
    {
        if (JsonNode.Parse(line) is not JsonObject message) return;

        JsonNode? id = message["id"];
        if (message["method"]?.GetValue<string>() is not string method)
        {
            if (id is JsonValue value && value.TryGetValue(out long requestId) && Pending.TryRemove(requestId, out TaskCompletionSource<AcpReply>? waiter))
                waiter.TrySetResult(ReplyOf(message));
            return;
        }

        JsonObject parameters = message["params"] as JsonObject ?? new JsonObject();
        if (id is null)
            onNotification(method, parameters);
        else
            _ = AnswerAsync(id.DeepClone(), method, parameters);
    }

    public void Close(string reason)
    {
        ClosedReason = reason;
        foreach (long id in Pending.Keys)
        {
            if (Pending.TryRemove(id, out TaskCompletionSource<AcpReply>? waiter))
                waiter.TrySetResult(new AcpReply.Failed(InternalError, reason));
        }
    }

    public Task NotifyAsync(string method, JsonObject parameters)
        => WriteAsync(new JsonObject { ["method"] = method, ["params"] = parameters });

    public async Task<AcpReply> RequestAsync(string method, JsonObject parameters, CancellationToken token)
    {
        long id = Interlocked.Increment(ref LastRequestId);
        TaskCompletionSource<AcpReply> waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[id] = waiter;

        try
        {
            // Checked after registering, so a close that has already swept Pending is still seen.
            if (ClosedReason is string closed) return new AcpReply.Failed(InternalError, closed);

            await WriteAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);

            using CancellationTokenRegistration cancel = token.Register(() => waiter.TrySetCanceled(token));
            return await waiter.Task.ConfigureAwait(false);
        }
        finally
        {
            Pending.TryRemove(id, out _);
        }
    }

    private static AcpReply ReplyOf(JsonObject message)
    {
        if (message["error"] is not JsonNode error) return new AcpReply.Succeeded(message["result"]);

        int code = error["code"] is JsonValue value && value.TryGetValue(out int number) ? number : InternalError;
        return new AcpReply.Failed(code, error["message"]?.GetValue<string>() ?? error.ToJsonString());
    }

    private async Task AnswerAsync(JsonNode id, string method, JsonObject parameters)
    {
        JsonObject reply = new() { ["id"] = id };
        try
        {
            if (await onRequest(method, parameters).ConfigureAwait(false) is JsonNode result)
                reply["result"] = result;
            else
                reply["error"] = Failure(MethodNotFound, $"Rhino does not handle {method}.");
        }
        catch (Exception ex)
        {
            reply["error"] = Failure(InternalError, ex.Message);
        }

        try
        {
            await WriteAsync(reply).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SdkTrace.Caught($"Answering {method}", ex);
        }
    }

    private static JsonObject Failure(int code, string message) => new() { ["code"] = code, ["message"] = message };

    private async Task WriteAsync(JsonObject message)
    {
        message["jsonrpc"] = "2.0";
        string line = message.ToJsonString();

        await WriteGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await input.WriteLineAsync(line).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }
    }

}

internal abstract record AcpReply
{

    private AcpReply() { }

    public sealed record Succeeded(JsonNode? Result) : AcpReply;

    public sealed record Failed(int Code, string Message) : AcpReply;

}
