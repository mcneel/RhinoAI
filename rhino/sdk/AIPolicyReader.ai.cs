using System;
using System.Linq;
using System.Reflection;

namespace Rhino.AI;

// RH-100462: the SDK's own read of the administrator switch DISABLE_RHINO_AI_TOOLS, so the policy doesn't
// depend on the RhinoAI plug-in having loaded. The SDK doesn't reference RhinoCommon, so Rhino 9.3+'s
// RhinoApp.IsRhinoAIToolsAllowed is found by reflection on the RhinoCommon already loaded in the process.
// Without RhinoCommon (the SDK outside Rhino), or on a Rhino without that property, the same HKLM value is
// read directly (MachinePolicy). Fails closed: a property that exists but throws, or any other error,
// means not allowed.
internal static class AIPolicyReader
{
    public static bool ReadAIToolsAllowed()
    {
        try
        {
            Assembly? rhinoCommon = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "RhinoCommon", StringComparison.OrdinalIgnoreCase));
            PropertyInfo? property = rhinoCommon?.GetType("Rhino.RhinoApp", throwOnError: false)
                ?.GetProperty("IsRhinoAIToolsAllowed", BindingFlags.Public | BindingFlags.Static);
            if (property?.PropertyType == typeof(bool))
                return (bool)property.GetValue(null)!;
            return !MachinePolicy.IsDisabled("DisableRhinoAITools");
        }
        catch (Exception)
        {
            return false;
        }
    }
}
