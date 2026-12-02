using System;
using System.IO;
using System.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Rhino.AI;

/// <summary>
/// Storage for the current Agents
/// </summary>
public sealed class Agents
{

    [JsonInclude]
    [JsonPropertyName(nameof(Definitions))]
    private ConcurrentDictionary<Guid, IAgentDefinition> PrivateDefinitions { get; set; } = new();
    [JsonIgnore]
    public IReadOnlyCollection<IAgentDefinition> Definitions => PrivateDefinitions.Values.Where(def => !def.Deleted).ToList();

    [JsonIgnore]
    public IAgentDefinition? PreferredDefinition => FromId(AIInstances.Preferences.PreferedAgentId);

    internal bool Add(IAgentDefinition definition)
        => PrivateDefinitions.TryAdd(definition.Id, definition);

    internal bool Remove(Guid id)
        => PrivateDefinitions.TryRemove(id, out _);

    internal bool Delete(Guid id)
    {
        if (FromId(id) is not IAgentDefinition def) return false;

        def.Deleted = true;
        return true;
    }

    public bool Exists(IAgentDefinition? definition)
        => definition is not null && FromId(definition.Id) is not null;

    private bool LoadAgentsFromJson()
    {
        try
        {
            using Stream? stream = typeof(Agents).Assembly.GetManifestResourceStream("Rhino.AI.Definitions.json");
            using StreamReader reader = new(stream!);
            string json = reader.ReadToEnd();
            
            IReadOnlyList<AgentDefinition>? definitions = AgentDefinitionsJson.Parse(json);
            if (definitions is null) return false;

            foreach (AgentDefinition definition in definitions)
            {
                Add(definition);
            }

            return true;
        }
        catch { }
        return false;
    }

    // NOTE : These are ONLY ones used for the AI Panel
    private Dictionary<uint, List<Agent>> ActiveAgents { get; } = [];

    public Agents()
    {
        LoadAgentsFromJson();
    }

    public bool TryRegisterAgent(uint id, Agent agent)
    {
        ActiveAgents.TryGetValue(id, out List<Agent>? agents);
        agents ??= new();
        agents.Add(agent);
        ActiveAgents[id] = agents;

        return true;
    }

    public IAgentDefinition? FromParameters(string vendor, AgentType type)
    {
        if (PreferredDefinition is { } preferred && Matches(preferred, vendor, type))
            return preferred;

        return Definitions.Where(definition => Matches(definition, vendor, type))
                          .OrderByDescending(definition => definition is CliAgentDefinition)
                          .ThenBy(definition => definition.DisplayName, StringComparer.OrdinalIgnoreCase)
                          .FirstOrDefault();
    }

    private static bool Matches(IAgentDefinition definition, string vendor, AgentType type)
    {
        if (!definition.Enabled) return false;
        if (!string.Equals(definition.Vendor, vendor, StringComparison.OrdinalIgnoreCase)) return false;

        bool kindMatches = type switch
        {
            AgentType.Cli => definition is CliAgentDefinition,
            AgentType.Api or AgentType.Local => definition is HttpAgentDefinition,
            AgentType.Unknown => true,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };

        return kindMatches && definition.Available;
    }

    internal IAgentDefinition? FromId(Guid id)
        => PrivateDefinitions.TryGetValue(id, out IAgentDefinition? def) && !def.Deleted ? def : null;

}

public enum AgentType { Unknown = 0, Cli, Api, Local }
