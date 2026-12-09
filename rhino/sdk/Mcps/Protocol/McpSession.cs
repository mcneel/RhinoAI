using System;

namespace Rhino.AI.Mcps;

internal sealed record McpSession(WeakReference<Agent> Agent, Harness Harness, Mcp Mcp);
