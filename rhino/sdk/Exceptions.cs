using System;
using System.Net.Http;

namespace Rhino.AI;

internal sealed class AgentNotReadyException(AgentNotReadyReason reason)
    : InvalidOperationException($"The agent is not ready: {reason}.")
{
    public AgentNotReadyReason Reason { get; } = reason;
}

internal enum AgentNotReadyReason { Removed, Disabled, Unavailable }

internal sealed class OverloadedException(string vendor, int statusCode, TimeSpan? retryAfter, string reason)
    : HttpRequestException($"{vendor} rejected the request ({statusCode}): {reason}")
{
    public string Vendor { get; } = vendor;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}

[Experimental("AI0001")]
public sealed class PermissionException(string message) : Exception(message) { }

internal sealed class RateLimitedException(string vendor, TimeSpan retryAfter, string reason)
    : HttpRequestException($"{vendor} rejected the request (429): {reason}")
{
    public string Vendor { get; } = vendor;

    public TimeSpan RetryAfter { get; } = retryAfter;
}
