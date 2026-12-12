using System;
using System.Reflection;

namespace Rhino.AI;

internal static class KillSwitch
{

    public static bool NoAI { get; }
    public static bool NoMCP { get; }

    public static bool YesAI => !NoAI;
    public static bool YesMCP => !NoMCP;


    static KillSwitch()
    {
        NoAI = !IsAllowed("IsRhinoAIToolsAllowed");
        NoMCP = !IsAllowed("IsRhinoMCPAllowed");
    }

    // Absent (no RhinoCommon, as in tests, or a Rhino before 9.3) means allowed; present but unreadable means disabled.
    private static bool IsAllowed(string propertyName)
    {
        try
        {
            foreach (Assembly? assem in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assem?.GetName()?.Name is not string name) continue;
                if (string.Equals(name, "sdk.tests", StringComparison.OrdinalIgnoreCase)) return true;
                
                // AI : Add more rigorous check, maybe against the strong name?
                if (!string.Equals(name, "RhinoCommon", StringComparison.OrdinalIgnoreCase)) continue;

                Type? propertyType = assem?.GetType("Rhino.RhinoApp", throwOnError: false);
                if (propertyType is null) continue;

                PropertyInfo? info = propertyType.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static);
                // Should this Check the registry as a fallback?
                if (info is null) return false;

                return info.GetValue(null) is bool result && result;
            }

            return false;
        }
        catch (Exception ex)
        {
            SdkTrace.Caught("Attempted to get AI permissions", ex);
            return false;
        }
    }

}
