namespace Rhino.AI.Router;

// RH-100462: an administrator turned off Rhino's MCP server (DISABLE_RHINO_MCP=1, which writes
// HKLM\SOFTWARE\McNeel\DisableRhinoMCP). Rhino then never opens the listener the router talks to, so
// launching Rhino with _MCPSpawn would only end in a startup timeout. The router checks first and fails
// at once with a message that says why.
public sealed class McpDisabledByPolicyException()
    : Exception("Rhino's MCP server is turned off by your administrator (DISABLE_RHINO_MCP), so AI apps " +
        "outside Rhino can't connect to Rhino or control it. Ask your administrator to turn it back on.");

internal static class McpPolicy
{
    // Read on every check (one registry read), so a change by the administrator applies to the next call.
    // Uses the Rhino-free MachinePolicy linked from the SDK, so it follows the same rules as Rhino itself.
    // Settable for the tests only.
    internal static Func<bool> IsDisabled { get; set; } = DefaultIsDisabled;

    internal static bool DefaultIsDisabled() => MachinePolicy.IsDisabled("DisableRhinoMCP");

    public static void ThrowIfDisabled()
    {
        if (IsDisabled())
            throw new McpDisabledByPolicyException();
    }
}
