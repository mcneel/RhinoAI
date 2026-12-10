using System;

using Microsoft.Win32;

namespace Rhino.AI;

// RH-100462: reads an administrator switch (DisableRhinoMCP, DisableRhinoAITools) from HKLM\SOFTWARE\McNeel,
// for code that can't ask Rhino 9.3+ through RhinoApp.IsRhinoMCPAllowed / IsRhinoAIToolsAllowed: an older
// Rhino, the SDK running outside Rhino, or the MCP router. HKLM only, never HKCU, so a standard user can't
// turn a feature back on. These rules must match RhIsDisabledByMachinePolicy in src4/rhino4/rhino3.cpp:
//   - Missing (the key or the value): the switch is off, the feature is allowed.
//   - A string (REG_SZ, or REG_EXPAND_SZ read as stored, never expanded): starting 0/n/f in any case is
//     allowed; any other string, empty included, disables.
//   - A DWORD or QWORD: nonzero disables, 0 doesn't.
//   - Fails closed: any other open or read error (access denied, unreadable), or a value of any other
//     type, disables.
// Lives in the SDK so AIInstances can use it; the plug-in uses it through InternalsVisibleTo (R9) or links
// this file (R8), and the router links it. Rhino-free so the unit tests can link it.
internal static class MachinePolicy
{
    private const string McNeelKey = @"SOFTWARE\McNeel";

    public static bool IsDisabled(string valueName)
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            return false;
        return IsDisabled(OpenMcNeelKey, valueName);
    }

#pragma warning disable CA1416 // Windows only: IsDisabled(string) checks first (net48 has no OperatingSystem.IsWindows)
    // Null when the key is missing; throws (SecurityException, UnauthorizedAccessException) when it exists
    // but can't be opened.
    private static RegistryKey? OpenMcNeelKey()
    {
        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return hklm.OpenSubKey(McNeelKey);
    }

    // The rules above, with the key opened by openKey, so the tests can feed in a missing key (null), a
    // scratch key or an open that throws without touching HKLM. Disposes the key it gets.
    // DoNotExpandEnvironmentNames: a REG_EXPAND_SZ is judged as stored, never expanded with this user's
    // environment.
    internal static bool IsDisabled(Func<RegistryKey?> openKey, string valueName)
    {
        try
        {
            using RegistryKey? key = openKey();
            if (key is null)
                return false; // no key, so no value: the switch is off
            return IsDisabledValue(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        }
        catch (Exception)
        {
            return true; // the key or value exists but can't be read: fail closed
        }
    }
#pragma warning restore CA1416

    internal static bool IsDisabledValue(object? value) => value switch
    {
        null => false,
        int dword => dword != 0,
        long qword => qword != 0,
        string s => s.Length == 0 || "0nNfF".IndexOf(s[0]) < 0,
        _ => true,
    };
}
