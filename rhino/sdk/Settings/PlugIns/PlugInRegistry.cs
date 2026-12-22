using System;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace Rhino.AI.PlugIns;

// TODO : Tokens, Permissions and PlugIns are per-process and not saved; only trust persists (SavedEntries). Decide how the registry should persist.
/// <summary>
/// Registry for PlugIn Tokens. Required for permissions.
/// </summary>
[Experimental("AI0001")]
public class PlugInRegistry
{
    // TODO : Instances!

    private sealed record PlugInPermission(bool Allowed);

    private Dictionary<PlugInToken, PlugInPermission> Permissions { get; } = [];
    private Dictionary<Assembly, PlugInToken> Tokens { get; } = [];

    private Dictionary<PlugInToken, AgenticPlugIn> PrivatePlugIns { get; } = [];
    internal IReadOnlyDictionary<PlugInToken, AgenticPlugIn> PlugIns => PrivatePlugIns;

    /// <summary>
    /// Register a PlugIn in the permissions system. This method will always return the same token instance to the assembly that calls it.
    /// </summary>
    /// <returns>A Token for the requesting Assembly</returns>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization | MethodImplOptions.Synchronized)]
    public static PlugInToken? Register()
    {
        try
        {
            Assembly assembly = Assembly.GetCallingAssembly();
            if (AIInstances.Registry.Tokens.TryGetValue(assembly, out PlugInToken? token)) return token;

            GuidAttribute guidAttribute = assembly.GetCustomAttribute<GuidAttribute>()
                ?? throw new InvalidOperationException($"{assembly.FullName} has no [assembly: Guid] attribute");

            Guid id = Guid.Parse(guidAttribute.Value);
            if (id == Guid.Empty) return null;

            string name = assembly.GetName()?.Name ?? assembly.FullName ?? id.ToString();
            if (name.StartsWith("rhinocodeplatform", StringComparison.OrdinalIgnoreCase))
            {
                name = "Script Editor";
            }

            token = new(id, name);

            bool permission = SavedPermissions.TryGetValue(id, out PlugInPermissionEntry? saved) ? saved.Enabled : IsTrustedByDefault(id);

            AIInstances.Registry.Tokens[assembly] = token;
            AIInstances.Registry.Permissions[token] = new PlugInPermission(permission);

            AIInstances.Registry.PrivatePlugIns.Add(token, AgenticPlugIn.From(assembly, id, name));

            return token;
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Checks a <see cref="PlugInToken"/> for user granted permissions
    /// </summary>
    /// <param name="token">A permissions token for a PlugIn</param>
    /// <returns>True if the user has granted permission for the PlugIn</returns>
    public static bool HasPermission(PlugInToken token)
    {
        if (ByPass) return true;
        return IsAllowed(token);
    }

    internal static bool IsAllowed(PlugInToken token)
        => AIInstances.Registry.Permissions.TryGetValue(token, out PlugInPermission? permission) && permission.Allowed;

    // RhinoCode is users running their own scripts (see Rhino3DProjectServer.TryRegisterAIToken).
    internal static bool IsTrustedByDefault(Guid id)
        => id == new Guid("f39f3e8f-9eb3-4c41-a74b-9ce4ef2ec3c7")
        || id == new Guid("2668d7ed-f507-4a68-8295-8172147a0e39");

    private static Dictionary<Guid, PlugInPermissionEntry> SavedPermissions { get; } = [];

    internal static IReadOnlyList<PlugInPermissionEntry> SavedEntries => SavedPermissions.Values.ToList();

    internal static void ApplySavedPermissions(IReadOnlyList<PlugInPermissionEntry> saved)
    {
        foreach (PlugInPermissionEntry entry in saved)
        {
            SavedPermissions[entry.Id] = entry;
        }

        foreach (PlugInToken token in AIInstances.Registry.Tokens.Values)
        {
            if (SavedPermissions.TryGetValue(token.Id, out PlugInPermissionEntry? entry))
                AIInstances.Registry.Permissions[token] = new PlugInPermission(entry.Enabled);
        }
    }

    internal static Dictionary<PlugInToken, List<ISkill>> PrivatePanelSkills { get; } = [];
    public static IReadOnlyCollection<ISkill> PanelSkills => PrivatePanelSkills.SelectMany(pps => pps.Value).ToArray();

    /// <summary>
    /// Registers a skill with the AI Panel
    /// </summary>
    /// <param name="token">A permissions token for a PlugIn</param>
    /// <param name="skill">The skill to register</param>
    /// <returns>true on success, false otherwise</returns>
    public static bool RegisterPanelSkill(PlugInToken token, ISkill skill)
    {
        PrivatePanelSkills.TryGetValue(token, out List<ISkill>? skills);
        skills ??= new();

        if (skills.Any(s => IsEqual(s, skill))) return false;

        skills.Add(skill);
        PrivatePanelSkills[token] = skills;
        return true;
    }

    public static bool IsEnabled(Mcp toTest, bool defaultValue = true)
    {
        foreach (KeyValuePair<PlugInToken, List<Mcp>> privateMcp in PrivatePanelMcps)
        {
            foreach (Mcp mcp in privateMcp.Value)
            {
                if (!ReferenceEquals(mcp, toTest)) continue;
                return IsAllowed(privateMcp.Key);
            }
        }

        return defaultValue;
    }

    private static bool IsEqual(ISkill a, ISkill b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (!string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(a.Description, b.Description, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    internal static Dictionary<PlugInToken, List<Mcp>> PrivatePanelMcps { get; } = [];
    public static IReadOnlyCollection<Mcp> PanelMcps => PrivatePanelMcps.SelectMany(pps => pps.Value).ToArray();

    /// <summary>
    /// Registers an MCP with the AI Panel
    /// </summary>
    /// <param name="token">A permissions token for a PlugIn</param>
    /// <param name="mcp">The mcp to register. Do not use this same instance with other Harnesses or Agents</param>
    /// <returns>true on success, false otherwise</returns>
    public static bool RegisterPanelMcp(PlugInToken token, Mcp mcp)
    {
        PrivatePanelMcps.TryGetValue(token, out List<Mcp>? Mcps);
        Mcps ??= new();

        if (Mcps.Any(s => IsEqual(s, mcp))) return false;

        Mcps.Add(mcp);
        PrivatePanelMcps[token] = Mcps;
        return true;
    }

    private static bool IsEqual(Mcp a, Mcp b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (!string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.Tools.Count != b.Tools.Count) return false;

        string[] aNames = a.Tools.Keys.ToArray();
        string[] bNames = b.Tools.Keys.ToArray();

        for (int i = 0; i < a.Tools.Count; i++)
        {
            if (!string.Equals(aNames[i], bNames[i], StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }

    private const string BYPASS_ENV_VAR = "BYPASS_AI_PERMISSIONS";
    private static bool ByPass { get; } = false;

    static PlugInRegistry()
    {
        try
        {
            string? value = Environment.GetEnvironmentVariable(BYPASS_ENV_VAR);
            ByPass = bool.TryParse(value, out bool result) && result;
        }
        catch { }
    }

    // TODO : Holds a live Assembly, so it is per-process and is not saved. Resolve with the registry TODO above.
    public class AgenticPlugIn
    {
        public Guid Id { get; }

        public string Name { get; }

        public string? IconResource { get; }

        public Assembly Assembly { get; }

        private AgenticPlugIn(Assembly assembly, Guid id, string name, string? iconResource)
        {
            Assembly = assembly;
            Id = id;
            Name = name;
            IconResource = iconResource;
        }

        internal static AgenticPlugIn From(Assembly assembly, Guid id, string name)
            => new(assembly, id, name, IconResourceOf(assembly));

        // [assembly: PlugInDescription(DescriptionType.Icon, "Rhino.AI.Panel_light.ico")], read by name because the SDK does not reference RhinoCommon.
        private static string? IconResourceOf(Assembly assembly)
        {
            const int IconDescriptionType = 8;
            try
            {
                foreach (object attrib in assembly.GetCustomAttributes(false))
                {
                    Type type = attrib.GetType();
                    if (!string.Equals(type.Name, "PlugInDescriptionAttribute", StringComparison.OrdinalIgnoreCase)) continue;
                    if (type.GetProperty("DescriptionType")?.GetValue(attrib) is not object kind || Convert.ToInt32(kind) != IconDescriptionType) continue;
                    if (type.GetProperty("Value")?.GetValue(attrib) is string resource) return resource;
                }
            }
            catch { }

            return null;
        }
    }

}
