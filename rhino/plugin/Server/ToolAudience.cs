namespace Rhino.AI.Server;

// `/` serves external MCP clients and the router; `/agent` serves the in-Rhino panel agent.
internal enum ToolAudience
{
    Everyone,
    PanelOnly,
    ExternalOnly,
}
