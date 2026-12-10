using System.Collections.Generic;
using System.Text.Json;

using Rhino.AI.PlugIns;
using Rhino.AI.Statistics;

namespace Rhino.AI;

/// <summary>
/// All of the static instances
/// </summary>
public static class AIInstances
{

    public static Agents Agents { get; private set; } = new();

    public static UserPreferences Preferences { get; private set; } = new();

    internal static PlugInRegistry Registry { get; } = new();

    internal static PlugInStatistics Statistics { get; private set; } = new();

    internal static UserConversations Conversations { get; private set; } = new();

    private static JsonSerializerOptions Options { get; } = new()
    {
        AllowTrailingCommas = true,
    };

    internal static bool LoadFromJson(string json, out string? error)
    {
        try
        {
            AIInstanceShell? shell = JsonSerializer.Deserialize<AIInstanceShell>(json, Options);
            if (shell is null)
            {
                error = "The JSON is null.";
                return false;
            }
            if (shell.Agents is null)
            {
                error = "Agents is missing.";
                return false;
            }
            if (shell.Prefs is null)
            {
                error = "Prefs is missing.";
                return false;
            }

            shell.Agents.UpdateDefinitions();
            Agents = shell.Agents;
            Preferences = shell.Prefs;
            Statistics = shell.Statistics ?? Statistics;
            PlugInRegistry.ApplySavedPermissions(shell.PlugInTrust ?? []);
        }
        catch (System.Exception ex)
        {
            error = ex.Message;
            return false;
        }

        error = null;
        return true;
    }

    internal static string SerializeToJson()
        => JsonSerializer.Serialize(new AIInstanceShell(Agents, Preferences, Statistics, PlugInRegistry.SavedEntries), Options);

    private sealed record AIInstanceShell(Agents Agents,
                                          UserPreferences Prefs,
                                          PlugInStatistics? Statistics,
                                          IReadOnlyList<PlugInPermissionEntry>? PlugInTrust);

    // RH-100462: false when an administrator turned off Rhino's AI tools (DISABLE_RHINO_AI_TOOLS); the SDK
    // then hands out no agents and refuses to run turns. Worked out here (AIPolicyReader), once and
    // fail-closed, rather than set by the RhinoAI plug-in, so it holds whether or not the plug-in loaded
    // and no other code can change it.
    internal static bool AIToolsAllowed
    {
        get
        {
#if EXPOSE_INTERNALS_TO_TESTS
            if (AIToolsAllowedForTests is bool forced)
                return forced;
#endif
            return s_aiToolsAllowed.Value;
        }
    }

    private static readonly System.Lazy<bool> s_aiToolsAllowed = new(AIPolicyReader.ReadAIToolsAllowed);

#if EXPOSE_INTERNALS_TO_TESTS
    // Test-only seam, compiled only into Debug builds (sdk.csproj, ExposeInternalsToTests) for sdk.tests:
    // forces AIToolsAllowed, and null reads the real policy. Tests must reset it to null in a finally.
    internal static bool? AIToolsAllowedForTests { get; set; }
#endif

}
