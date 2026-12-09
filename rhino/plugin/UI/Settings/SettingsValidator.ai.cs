using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal static class SettingsValidator
{
    public static IReadOnlyList<SettingsProblem> Problems(IReadOnlyList<AgentDraft> agents, string? defaultAgentId)
    {
        List<SettingsProblem> problems = [];
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        HashSet<Guid> ids = [];
        foreach (AgentDraft agent in agents)
            problems.AddRange(AgentProblems(agent, names, ids));

        if (defaultAgentId is string preferred && !agents.Any(agent => agent.Id == preferred))
            problems.Add(new SettingsProblem(null, "defaultAgentId", "The default agent must be one of your agents."));

        return problems;
    }

    private static List<SettingsProblem> AgentProblems(AgentDraft agent, HashSet<string> takenNames, HashSet<Guid> takenIds)
    {
        List<SettingsProblem> problems = [];
        void Add(string? field, string message) => problems.Add(new SettingsProblem(agent.Id, field, message));

        if (!Guid.TryParse(agent.Id, out Guid id))
            Add(null, "This agent has an invalid ID.");
        else if (!takenIds.Add(id))
            Add(null, "Another agent has the same ID.");

        string name = agent.Name.Trim();
        if (name.Length == 0)
            Add("name", Localization.LocalizeString("Enter a name for this agent.", 468));
        else if (!takenNames.Add(name))
            Add("name", Localization.LocalizeString("Another agent already has this name.", 469));

        if (agent.Vendor.Trim().Length == 0)
            Add("vendor", "Choose a vendor.");

        switch (agent.Connection)
        {
            case CliConnectionDraft cli:
                if (!cli.WindowsPaths.Concat(cli.MacPaths).Any(path => path.Enabled && path.Path.Trim().Length > 0))
                    Add("paths", Localization.LocalizeString("Add at least one search path.", 470));
                break;

            case ApiConnectionDraft api:
                if (!HttpAddress.IsValid(api.Host))
                    Add("host", Localization.LocalizeString("Enter a full http or https address.", 471));
                if (api.Key is SetKey set && set.Value.Trim().Length == 0)
                    Add("key", Localization.LocalizeString("Enter an API key.", 472));
                if (api.Key is SetKey && string.IsNullOrWhiteSpace(api.KeyName))
                    Add("keyName", Localization.LocalizeString("Enter a key name so Rhino can save this API key.", 473));
                break;

            case LocalConnectionDraft local:
                if (!HttpAddress.IsValid(local.Host))
                    Add("host", Localization.LocalizeString("Enter a full http or https address.", 474));
                if (local.ModelsRoute.Trim().Length == 0)
                    Add("modelsRoute", "Enter the route that lists the models, such as /v1/models.");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(agent), agent.Connection, null);
        }

        List<string> modelIds = agent.Models
            .Select(model => (Id: model.Id.Trim(), Name: model.Name.Trim()))
            .Where(model => model.Id.Length > 0 || model.Name.Length > 0)
            .Select(model => model.Id)
            .ToList();

        if (modelIds.Any(modelId => modelId.Length == 0))
            Add("models", Localization.LocalizeString("Every model needs an ID.", 475));

        HashSet<string> seen = new(StringComparer.Ordinal);
        if (modelIds.FirstOrDefault(modelId => modelId.Length > 0 && !seen.Add(modelId)) is string repeated)
            Add("models", string.Format(Localization.LocalizeString("Each model ID can only be listed once. {0} appears more than once.", 476), repeated));

        if (agent.Models.FirstOrDefault(model => model.Id.Trim().Length > 0 && !OutputTokenLimit.TryParse(model.MaxOutputTokens, out _)) is ModelEntry badLimit)
            Add("models", string.Format(Localization.LocalizeString("Max output tokens for {0} must be a whole number above zero, or blank.", 477), badLimit.Id.Trim()));

        string defaultModel = agent.DefaultModelId?.Trim() ?? string.Empty;
        if (defaultModel.Length > 0 && !modelIds.Any(modelId => string.Equals(modelId, defaultModel, StringComparison.OrdinalIgnoreCase)))
            Add("defaultModelId", "The default model must be one of this agent's models.");

        return problems;
    }
}
