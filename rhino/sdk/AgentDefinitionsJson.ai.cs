using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;

using Rhino.AI.Models;

namespace Rhino.AI;

internal static class AgentDefinitionsJson
{

    private static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    // Invalid entries are skipped rather than failing the document, so one bad custom definition cannot hide the rest.
    public static IReadOnlyList<AgentDefinition>? Parse(string json)
    {
        DefinitionsDto? root;
        try
        {
            root = JsonSerializer.Deserialize<DefinitionsDto>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root?.Definitions is null) return null;

        List<AgentDefinition> definitions = new(root.Definitions.Count);
        foreach (DefinitionDto dto in root.Definitions)
        {
            if (ToDefinition(dto) is not AgentDefinition definition) continue;
            definitions.Add(definition);
        }

        return definitions;
    }

    private static AgentDefinition? ToDefinition(DefinitionDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name)) return null;
        if (string.IsNullOrWhiteSpace(dto.Company)) return null;
        if (ToPlatforms(dto.Platforms) is not Platform platforms) return null;

        AgentDefinition? definition = dto.Kind?.ToLowerInvariant() switch
        {
            "cli" => new CliAgentDefinition(dto.Company, dto.Name)
            {
                Id = dto.Id ?? Guid.NewGuid(),
                Platforms = platforms,
                WinSearchPaths = ToSearchPaths(dto.SearchPaths?.Win),
                MacSearchPaths = ToSearchPaths(dto.SearchPaths?.Mac),
            },
            "api" or "local" => ToHttp(dto, dto.Company, dto.Name, platforms),
            _ => null,
        };

        if (definition is null) return null;

        definition.Enabled = dto.Enabled;
        definition.DefaultPrompt = dto.DefaultPrompt ?? "";
        definition.SvgIcon = dto.SvgIcon ?? "";
        definition.AvailableEfforts = [.. (dto.Efforts ?? []).Where(effort => !string.IsNullOrWhiteSpace(effort))];
        string? firstModelId = null;
        foreach (ModelDto model in dto.Models ?? [])
        {
            if (string.IsNullOrWhiteSpace(model.Id)) continue;
            if (model.MaxOutputTokens is <= 0) continue;
            definition.Add(new ModelDefinition(dto.Company, model.Display ?? model.Id, model.Id) { MaxOutputTokens = model.MaxOutputTokens });
            firstModelId ??= model.Id;
        }

        definition.DefaultModelId = dto.DefaultModel ?? firstModelId ?? "";

        return definition;
    }

    private static List<SearchPath> ToSearchPaths(List<SearchPathDto>? paths)
    {
        List<SearchPath> result = new(paths?.Count ?? 0);
        foreach (SearchPathDto path in paths ?? [])
        {
            if (string.IsNullOrWhiteSpace(path.Path)) continue;
            result.Add(new SearchPath(path.Path, path.Enabled ?? true));
        }

        return result;
    }

    private static HttpAgentDefinition? ToHttp(DefinitionDto dto, string vendor, string name, Platform platforms)
    {
        if (!Uri.TryCreate(dto.Host, UriKind.Absolute, out _)) return null;
        if (ToProtocol(dto.Protocol) is not ProtocolKind protocol) return null;

        return new HttpAgentDefinition(vendor, name)
        {
            Id = dto.Id ?? Guid.NewGuid(),
            Platforms = platforms,
            Host = dto.Host,
            Protocol = protocol,
            ModelsRoute = dto.ModelsRoute,
            ApiKeyEnvVar = dto.EnvVar,
        };
    }

    private static ProtocolKind? ToProtocol(string? protocol)
        => protocol?.ToLowerInvariant() switch
        {
            null => ProtocolKind.Default,
            "messages" => ProtocolKind.Messages,
            "chatcompletions" => ProtocolKind.Completions,
            "responses" => ProtocolKind.Responses,
            "generatecontent" => ProtocolKind.Default,
            _ => null,
        };

    private static Platform? ToPlatforms(List<string>? platforms)
    {
        if (platforms is null) return Platform.All;

        Platform result = Platform.None;
        foreach (string platform in platforms)
        {
            Platform? parsed = platform.ToLowerInvariant() switch
            {
                "win" => Platform.Windows,
                "mac" => Platform.OSX,
                _ => null,
            };

            if (parsed is not Platform flag) return null;
            result |= flag;
        }

        return result;
    }

    private sealed record DefinitionsDto(List<DefinitionDto>? Definitions);

    private sealed record DefinitionDto(
        Guid? Id,
        string? Kind,
        string? Name,
        string? Company,
        bool Enabled,
        string? DefaultPrompt,
        string? DefaultModel,
        string? SvgIcon,
        List<string>? Platforms,
        SearchPathsDto? SearchPaths,
        string? Host,
        string? Protocol,
        string? EnvVar,
        string? ModelsRoute,
        List<string>? Efforts,
        List<ModelDto>? Models);

    private sealed record SearchPathsDto(List<SearchPathDto>? Win, List<SearchPathDto>? Mac);

    private sealed record SearchPathDto(string? Path, bool? Enabled);

    private sealed record ModelDto(string? Display, string? Id, int? MaxOutputTokens);

}
