using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Agents;

internal sealed class BuiltInAgentCatalog
{
    private readonly Dictionary<(string Id, string Version), BuiltInAgentDefinition> _definitions = [];

    public BuiltInAgentCatalog(IServiceProvider services)
    {
        var tools = services.GetKeyedServices<AgentToolRegistration>(KeyedService.AnyKey)
            .Select(tool => tool.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var definition in services.GetKeyedServices<BuiltInAgentDefinition>(KeyedService.AnyKey))
        {
            foreach (var tool in definition.Tools)
            {
                if (tool.Required && !tools.Contains(tool.Id))
                {
                    throw new InvalidOperationException($"Built-in agent '{definition.Id}' version '{definition.Version}' references unknown tool '{tool.Id}'.");
                }
            }
            if (!_definitions.TryAdd((definition.Id, definition.Version), definition))
            {
                throw new InvalidOperationException($"Duplicate built-in agent '{definition.Id}' version '{definition.Version}'.");
            }
        }
    }

    public IEnumerable<BuiltInAgentDefinition> Definitions => _definitions.Values
        .OrderBy(definition => definition.Title, StringComparer.Ordinal)
        .ThenBy(definition => definition.Id, StringComparer.Ordinal)
        .ThenBy(definition => definition.Version, StringComparer.Ordinal);

    public BuiltInAgentDefinition Get(string id, string version) =>
        _definitions.GetValueOrDefault((id, version)) ?? throw new JobFailedException("agent_definition_unavailable",
            "This built-in agent version is no longer available. Choose an available version to start a new run.");

    public AgentDefinitionSnapshot Snapshot(string id, string version, AgentRunToolSelection[] selections)
    {
        var definition = Get(id, version);
        var snapshot = new AgentDefinitionSnapshot(id, version, definition.Instructions, selections)
        {
            BuiltInTitle = definition.Title,
            BuiltInFingerprint = Fingerprint(definition),
            CardOutput = definition.CardOutput
        };
        Validate(snapshot);
        return snapshot;
    }

    public void Validate(AgentDefinitionSnapshot snapshot)
    {
        if (snapshot.BuiltInTitle is null)
        {
            return;
        }
        var definition = Get(snapshot.Id, snapshot.Revision);
        if (definition.Instructions != snapshot.Instructions || definition.Title != snapshot.BuiltInTitle
            || Fingerprint(definition) != snapshot.BuiltInFingerprint || definition.CardOutput != snapshot.CardOutput)
        {
            throw new JobFailedException("agent_definition_changed",
                "This built-in agent changed without a new version. Ask the operator to publish a new version.");
        }
        if (snapshot.Tools.Any(selected => !definition.Tools.Any(tool => tool.Id == selected.Id))
            || definition.Tools.Any(tool => tool.Required && !snapshot.Tools.Any(selected => selected.Id == tool.Id)))
        {
            throw new JobFailedException("agent_definition_sources",
                "Choose the required sources listed for this agent version.");
        }
        if (DailyBriefing.Matches(snapshot) && snapshot.Tools.Length == 0)
        {
            throw new JobFailedException("agent_definition_sources", "Choose at least one source for Daily Briefing.");
        }
    }

    private static string Fingerprint(BuiltInAgentDefinition definition) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(definition)));
}

internal static class BuiltInAgentCatalogRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddBuiltInAgentCatalog()
        {
            builder.Builder.Services.TryAddSingleton<BuiltInAgentCatalog>();
            return builder;
        }
    }
}
