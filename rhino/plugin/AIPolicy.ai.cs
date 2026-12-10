using System.Reflection;

using Rhino.UI;

namespace Rhino.AI;

// RH-100462: the administrator switches DISABLE_RHINO_MCP and DISABLE_RHINO_AI_TOOLS. Rhino 9.3+ reports
// them as RhinoApp.IsRhinoMCPAllowed / IsRhinoAIToolsAllowed. This plug-in compiles against an older
// RhinoCommon package, so they're found by reflection; on a Rhino without them the same HKLM values are
// read directly (MachinePolicy). Fixed for the session, like Rhino's own reads. There is deliberately no
// per-user, settings, command-line or environment override.
internal static class AIPolicy
{
    private static readonly Lazy<bool> s_mcp = new(() => Read("IsRhinoMCPAllowed", "DisableRhinoMCP"));
    private static readonly Lazy<bool> s_tools = new(() => Read("IsRhinoAIToolsAllowed", "DisableRhinoAITools"));

    /// <summary>False when an administrator turned off the MCP server, so AI apps outside Rhino can't connect.</summary>
    public static bool IsMcpAllowed => s_mcp.Value;

    /// <summary>False when an administrator turned off the AI tools: the panel, its agents and the AI commands.</summary>
    public static bool AreAIToolsAllowed => s_tools.Value;

    public static string McpDisabledMessage =>
        Localization.LocalizeString("The MCP server is turned off by your administrator (DISABLE_RHINO_MCP).", 498);

    public static string AIToolsDisabledMessage =>
        Localization.LocalizeString("Rhino's AI tools are turned off by your administrator (DISABLE_RHINO_AI_TOOLS).", 499);

    // The UI notices leave out the switch name; the command-line messages above keep it for administrators.
    public static string McpDisabledNotice =>
        Localization.LocalizeString("The MCP server is turned off by your administrator.", 500);

    public static string AIToolsDisabledNotice =>
        Localization.LocalizeString("Rhino's AI tools are turned off by your administrator.", 501);

    /// <summary>For a command's first line: prints the administrator message and returns true when MCP is off.</summary>
    public static bool RefuseIfMcpDisabled()
    {
        if (IsMcpAllowed)
            return false;
        RhinoApp.WriteLine($"[RhinoAI] {McpDisabledMessage}");
        return true;
    }

    /// <summary>For a command's first line: prints the administrator message and returns true when the AI tools are off.</summary>
    public static bool RefuseIfAIToolsDisabled()
    {
        if (AreAIToolsAllowed)
            return false;
        RhinoApp.WriteLine($"[RhinoAI] {AIToolsDisabledMessage}");
        return true;
    }

    private static bool Read(string property, string registryValue)
    {
        PropertyInfo? p = typeof(RhinoApp).GetProperty(property, BindingFlags.Public | BindingFlags.Static);
        if (p?.PropertyType == typeof(bool))
        {
            try
            { return (bool)p.GetValue(null)!; }
            catch (Exception)
            { return false; } // the switch exists but can't be read: fail closed
        }
        return !MachinePolicy.IsDisabled(registryValue);
    }
}
