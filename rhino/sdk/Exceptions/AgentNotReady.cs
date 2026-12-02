using System;

namespace Rhino.AI;

internal sealed class AgentNotReadyException(AgentNotReadyReason reason)
    : InvalidOperationException($"The agent is not ready: {reason}.")
{
    public AgentNotReadyReason Reason { get; } = reason;
}

internal enum AgentNotReadyReason { Removed, Disabled, Unavailable }
