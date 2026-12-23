using System;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Rhino.AI.Models;
using Rhino.AI.Paths;
using System.Text.Json.Serialization;

namespace Rhino.AI;

// NOTE : This, as a contract, feels correct. 
//        A User will want to create and modify definitions. Maybe a user wants TWO Claude API subscriptions.
//        Maybe the only difference is the default prompt
//        Maybe the user has a custom AI Endpoint! Local or Remote! A domain I don't know of, and all the necessary ingredients

/// <summary>
/// A Definition of an Agent, all the information required to correctly construct it.
/// </summary>
[JsonDerivedType(typeof(CliAgentDefinition), "cli")]
[JsonDerivedType(typeof(HttpAgentDefinition), "http")]
[Experimental("AI0001")]
public interface IAgentDefinition
{

    public Guid Id { get; }

    public string Vendor { get; }

    public string DisplayName { get; }

    public string DefaultPrompt { get; }

    public string SvgIcon { get; }

    // Search Path is valid OR API Key exists
    public bool Available { get; }

    public string DefaultModelId { get; set; }

    public string? CurrentModelId { get; internal set; }

    internal string ModelId { get; }

    public PermissionSet Permissions { get; }

    public bool Enabled { get; set; }

    public bool Deleted { get; internal set; }

    internal Platform Platforms { get; }

    public IReadOnlyCollection<ModelDefinition> AvailableModels { get; }

    public IReadOnlyList<string> AvailableEfforts { get; }

    public string CurrentEffort { get; }

    internal string? ExplicitEffort { get; }

    internal IEnumerable<Agent> RegisteredAgents { get; }

    internal void RegisterAgent(Agent agent);

    internal IModel? GetModel(string modelName);

    public Agent? GetAgent(PlugIns.PlugInToken token);

    public Agent? GetAgent(PlugIns.PlugInToken token, Harness harness);

    internal Agent? WithModel(PlugIns.PlugInToken token, string modelName);

}

internal abstract class AgentDefinition(string vendor, string displayName) : IAgentDefinition
{

    public Guid Id { get; init; } = Guid.NewGuid();

    public string Vendor { get; } = vendor;

    public string DisplayName { get; } = displayName;

    public string DefaultPrompt { get; set; } = "";

    public string SvgIcon { get; set; } = "";

    public string DefaultModelId { get; set; } = "";

    public string? CurrentModelId { get; set; }

    public bool Enabled { get; set; } = true;

    public bool Deleted { get; set; }

    [JsonInclude]
    public Platform Platforms { get; internal set; } = Platform.All;

    [JsonInclude]
    public PermissionSet Permissions { get; private set; } = new();

    [JsonInclude]
    [JsonPropertyName("Models")]
    protected HashSet<ModelDefinition> PrivateAvailableModels { get; init; } = [];
    [JsonIgnore]
    public IReadOnlyCollection<ModelDefinition> AvailableModels => PrivateAvailableModels.Where(model => !model.Deleted).ToList();

    internal IReadOnlyCollection<ModelDefinition> AllModels => PrivateAvailableModels;

    public const string DefaultEffort = "default";

    [JsonInclude]
    public IReadOnlyList<string> AvailableEfforts { get; internal set; } = [];

    public string CurrentEffort { get; set; } = DefaultEffort;

    public string? ExplicitEffort =>
        string.IsNullOrEmpty(CurrentEffort) || string.Equals(CurrentEffort, DefaultEffort, StringComparison.OrdinalIgnoreCase)
            ? null
            : CurrentEffort;

    public bool Add(ModelDefinition definition) => PrivateAvailableModels.Add(definition);

    internal void AddMissingModels(IEnumerable<ModelDefinition> defaults)
    {
        foreach (ModelDefinition model in defaults)
        {
            if (!PrivateAvailableModels.Any(known => string.Equals(known.ModelId, model.ModelId, StringComparison.OrdinalIgnoreCase)))
            {
                PrivateAvailableModels.Add(model);
            }
        }
    }

    public bool Add(IModel definition)
    {
        // TODO : IModel.Id?
        if (!PrivateAvailableModels.Add(new ModelDefinition(definition.Vendor, definition.Name, definition.Name))) return false;
        if (string.IsNullOrEmpty(CurrentModelId)) DefaultModelId = definition.Name;
        return true;
    }

    [JsonIgnore]
    public abstract bool Available { get; }

    protected List<WeakReference<Agent>> PrivateRegisteredAgents { get; } = [];
    [JsonIgnore]
    public IEnumerable<Agent> RegisteredAgents
    {
        get
        {
            foreach (WeakReference<Agent> agentRef in PrivateRegisteredAgents)
            {
                if (!agentRef.TryGetTarget(out Agent? agent)) continue;
                if (agent is null) continue;
                yield return agent;
            }
        }
    }

    public void RegisterAgent(Agent agent)
    {
        PrivateRegisteredAgents.Add(new(agent));
    }

    [JsonIgnore]
    public string ModelId => CurrentModelId ?? DefaultModelId ?? "";

    protected Agent? GetValidAgentOrNull(PlugIns.PlugInToken token, Harness harness, string? modelId = null)
    {
        Agent agent = new(this, token, harness, modelId ?? ModelId);
        return agent.Model is null ? null : agent;
    }

    public abstract IModel? GetModel(string modelName);

    public abstract Agent? WithModel(PlugIns.PlugInToken token, string modelName);

    public abstract Agent? GetAgent(PlugIns.PlugInToken token);
    
    public abstract Agent? GetAgent(PlugIns.PlugInToken token, Harness harness);

}

internal sealed record SearchPath(string Path, bool Enabled)
{
    public static bool IsEquals(SearchPath left, SearchPath right)
        => string.Equals(left.Path.Trim().Replace('\\', '/'), right.Path.Trim().Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
}

internal sealed class CliAgentDefinition(string vendor, string displayName) : AgentDefinition(vendor, displayName)
{

    public List<SearchPath> WinSearchPaths { get; init; } = [];
    public List<SearchPath> MacSearchPaths { get; init; } = [];

    public bool UseLocalSettings { get; set; }

    internal void AddMissingPaths(CliAgentDefinition defaults)
    {
        AddMissing(WinSearchPaths, defaults.WinSearchPaths);
        AddMissing(MacSearchPaths, defaults.MacSearchPaths);
        CachedPaths = null;
    }

    private static void AddMissing(List<SearchPath> saved, IEnumerable<SearchPath> defaults)
    {
        foreach (SearchPath defaultPath in defaults)
        {
            if (!saved.Any(existing => SearchPath.IsEquals(existing, defaultPath)))
                saved.Add(defaultPath);
        }
    }

    private List<string>? CachedPaths { get; set; }

    public IReadOnlyList<string> ValidPaths()
    {
        if (CachedPaths is null)
        {
            List<string> tempPaths = [];

            List<SearchPath> paths = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? WinSearchPaths : MacSearchPaths;
            foreach (SearchPath path in paths)
            {
                if (!path.Enabled) continue;
                foreach (string match in new Glob(path.Path, IncludeDirs: false).TruePaths)
                {
                    tempPaths.Add(match);
                }
            }

            CachedPaths = tempPaths;
        }

        return CachedPaths;
    }

    [JsonIgnore]
    public override bool Available => ValidPaths().Any();

    public override IModel? GetModel(string modelName)
    {
        ModelDefinition? def = AvailableModels.FirstOrDefault(pd => string.Equals(pd.ModelId, modelName, StringComparison.OrdinalIgnoreCase));
        if (def is null) return null;

        string? exePath = Vendor.Equals("openai", StringComparison.OrdinalIgnoreCase)
            ? FirstAtLeast(ValidPaths(), CodexVersion.Minimum, CodexVersion.Of)
            : ValidPaths().FirstOrDefault();

        IModel? model = Vendor.ToLowerInvariant() switch
        {
            "anthropic" => new ClaudeDesktopModel(def.ModelId, exePath, ExplicitEffort),
            "openai" => new CodexDesktopModel(def.ModelId, exePath, ExplicitEffort),
            // "google" => (n) => new GeminiDesktopModel(n),
            // "deepseek" => (n) => new DeepSeekDesktopModel(n),

            _ => null
        };

        return model;
    }

    // With none new enough the first is kept, so the handshake can name the stale copy instead of reporting nothing found.
    internal static string? FirstAtLeast(IReadOnlyList<string> paths, Version minimum, Func<string, Version?> versionOf)
        => paths.FirstOrDefault(path => versionOf(path) is Version version && version >= minimum) ?? paths.FirstOrDefault();

    public override Agent? WithModel(PlugIns.PlugInToken token, string modelName)
        => NewHarness(token) is Harness harness ? GetValidAgentOrNull(token, harness, modelName) : null;

    public override Agent? GetAgent(PlugIns.PlugInToken token)
        => NewHarness(token) is Harness harness ? GetAgent(token, harness) : null;

    private Harness? NewHarness(PlugIns.PlugInToken token) => Vendor.ToLowerInvariant() switch
    {
        "anthropic" => new ClaudeHarness(token),
        "openai" => new CodexHarness(token),
        // "google" => (n) => new GeminiHarness(n),
        // "deepseek" => (n) => new DeepSeekHarness(n),

        _ => null
    };

    public override Agent? GetAgent(PlugIns.PlugInToken token, Harness harness)
    {
        bool isVendorHarness = Vendor.ToLowerInvariant() switch
        {
            "anthropic" => harness is ClaudeHarness,
            "openai" => harness is CodexHarness,
            _ => false
        };

        if (!isVendorHarness)
            throw new ArgumentException($"{Vendor} CLI agents need their own CLI harness, not {harness.GetType().Name}.", nameof(harness));

        return GetValidAgentOrNull(token, harness);
    }

}

internal sealed class HttpAgentDefinition(string vendor, string displayName) : AgentDefinition(vendor, displayName)
{

    [JsonIgnore]
    public override bool Available => ModelsRoute is not null || HasApiKey;

    public string? Host { get; init; }

    public ProtocolKind Protocol { get; init; } = ProtocolKind.Default;

    // Local only
    public string? ModelsRoute { get; init; }

    [JsonPropertyName("envVar")]
    public string? ApiKeyEnvVar { get; init; }

    private string? PrivateApiKey { get; set; }

    private bool HasApiKey =>
        (PrivateApiKey ?? Environment.GetEnvironmentVariable(ApiKeyEnvVar ?? string.Empty)) is string known
            ? known.Length > 0
            : Secrets.Stasher.Exists(ApiKeyEnvVar ?? string.Empty);

    [JsonIgnore]
    public string? ApiKey
    {
        get => PrivateApiKey ??=
            (Environment.GetEnvironmentVariable(ApiKeyEnvVar ?? string.Empty)
            ?? Secrets.Stasher.GetSecret(ApiKeyEnvVar ?? string.Empty));
        set
        {
            if (string.IsNullOrEmpty(ApiKeyEnvVar)) return;

            if (string.IsNullOrEmpty(value))
            {
                Secrets.Stasher.TryDeleteSecret(ApiKeyEnvVar);
            }
            else
            {
                Secrets.Stasher.TrySetSecret(ApiKeyEnvVar, value);
            }

            PrivateApiKey = null;
        }
    }

    public override Agent? WithModel(PlugIns.PlugInToken token, string modelName)
        => GetValidAgentOrNull(token, new Harness(token), modelName);

    public override IModel? GetModel(string modelName)
    {
        ModelDefinition? def = AvailableModels.FirstOrDefault(pd => string.Equals(pd.ModelId, modelName, StringComparison.OrdinalIgnoreCase));
        if (def is null) return null;

        Func<string, IModel>? modelFactory = Vendor.ToLowerInvariant() switch
        {
            "anthropic" => Protocols(ClaudeModel.Default, ClaudeModel.Messages, ClaudeModel.Completions),
            "openai" => Protocols(ChatGptModel.Default, null, ChatGptModel.Completions, ChatGptModel.Responses),
            "google" => Protocols(GeminiModel.Default, null, GeminiModel.Completions, null),
            "deepseek" => Protocols(DeepSeekModel.Default, DeepSeekModel.Anthropic, DeepSeekModel.Completions, DeepSeekModel.Responses),
            "lm studio" => Protocols(LocalModel.Default, LocalModel.Anthropic, LocalModel.Completions, LocalModel.Responses),
            // TODO : Fix
            // "Ollama" => Protocols(null),
            "apple" => Protocols(LocalModel.Default, null, LocalModel.Completions, null),

            _ => Protocols(null, UnknownModel.Anthropic, UnknownModel.Completions, UnknownModel.Responses),
        };

        if (modelFactory is null) return null;

        IModel model = modelFactory.Invoke(def.ModelId);

        if (model is ApiModel apiModel)
        {
            // Ensure various properties are injected

            if (ApiKey is not null)
                apiModel.ApiKey = ApiKey;

            if (def.MaxOutputTokens is int maxOutputTokens)
                apiModel.MaxOutputTokens = maxOutputTokens;

            apiModel.Effort = ExplicitEffort;
        }

        return model;
    }

    private Func<string, IModel>? Protocols(Func<string, IModel> @default,
                                            Func<string, IModel>? messages = null,
                                            Func<string, IModel>? completions = null,
                                            Func<string, IModel>? responses = null)
        => Protocol switch
        {
            ProtocolKind.Default => @default,
            ProtocolKind.Messages => messages,
            ProtocolKind.Completions => completions,
            ProtocolKind.Responses => responses,

            _ => null
        };

    private Func<string, IModel>? Protocols(Func<string, Uri, IModel> @default,
                                            Func<string, Uri, IModel>? messages = null,
                                            Func<string, Uri, IModel>? completions = null,
                                            Func<string, Uri, IModel>? responses = null)
        => Protocol switch
        {
            _ when Host is null => null,

            ProtocolKind.Default when @default is not null => (m) => @default(m, new Uri(Host)),
            ProtocolKind.Messages when messages is not null => (m) => messages(m, new Uri(Host)),
            ProtocolKind.Completions when completions is not null => (m) => completions(m, new Uri(Host)),
            ProtocolKind.Responses when responses is not null => (m) => responses(m, new Uri(Host)),

            _ => null
        };

    private Func<string, IModel>? Protocols(Func<string, string, Uri, IModel>? @default,
                                            Func<string, string, Uri, IModel>? messages = null,
                                            Func<string, string, Uri, IModel>? completions = null,
                                            Func<string, string, Uri, IModel>? responses = null)
        => Protocol switch
        {
            _ when Host is null => null,

            ProtocolKind.Default when @default is not null => (m) => @default(m, Vendor, new Uri(Host)),
            ProtocolKind.Messages when messages is not null => (m) => messages(m, Vendor, new Uri(Host)),
            ProtocolKind.Completions when completions is not null => (m) => completions(m, Vendor, new Uri(Host)),
            ProtocolKind.Responses when responses is not null => (m) => responses(m, Vendor, new Uri(Host)),

            _ => null
        };

    public override Agent? GetAgent(PlugIns.PlugInToken token)
        => GetAgent(token, new Harness(token));

    public override Agent? GetAgent(PlugIns.PlugInToken token, Harness harness)
        => GetValidAgentOrNull(token, harness);

}

[Flags]
internal enum Platform { None = 0, Windows = 1, OSX = 2, All = Windows | OSX }

[Experimental("AI0001")]
public sealed record ModelDefinition(string Vendor, string DisplayName, string ModelId)
{

    // Never sent: the CLI or API falls back to whatever model it is configured to use.
    public const string DefaultId = "default";

    [JsonInclude]
    public bool Deleted { get; internal init; }

    private int? PrivateMaxOutputTokens { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxOutputTokens
    {
        get => PrivateMaxOutputTokens;
        init => PrivateMaxOutputTokens = value is null or > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(MaxOutputTokens), value, "The output token limit must be above zero.");
    }

    public static bool IsDefault(string? modelId) => string.Equals(modelId, DefaultId, StringComparison.OrdinalIgnoreCase);

}
