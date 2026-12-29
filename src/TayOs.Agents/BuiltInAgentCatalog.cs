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
            .ToLookup(tool => tool.Id, StringComparer.Ordinal);
        foreach (var definition in services.GetKeyedServices<BuiltInAgentDefinition>(KeyedService.AnyKey))
        {
            foreach (var tool in definition.Tools)
            {
                if (tool.Required && !tools.Contains(tool.Id))
                {
                    throw new InvalidOperationException($"Built-in agent '{definition.Id}' version '{definition.Version}' references unknown tool '{tool.Id}'.");
                }
                if (definition.Mode == BuiltInAgentMode.PreRead && tools[tool.Id].Any(registered => !registered.HasBriefingReader))
                {
                    throw new InvalidOperationException($"Built-in agent '{definition.Id}' version '{definition.Version}' pre-reads tool '{tool.Id}', which has no briefing reader.");
                }
            }
            if (!_definitions.TryAdd((definition.Id, definition.Version), definition))
            {
                throw new InvalidOperationException($"Duplicate built-in agent '{definition.Id}' version '{definition.Version}'.");
            }
        }
    }

    public IEnumerable<BuiltInAgentDefinition> Definitions => _definitions.Values
        .OrderBy(definition => definition.FeaturedOrder ?? int.MaxValue)
        .ThenBy(definition => definition.FeaturedOrder is null)
        .ThenBy(definition => definition.Title, StringComparer.Ordinal)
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

    internal BuiltInAgentDefinition GetPin(string name, string id, string version, string? fingerprint)
    {
        if (!_definitions.TryGetValue((id, version), out var definition))
        {
            throw AgentSubagents.Unavailable(name, "pins a built-in version that is no longer installed.");
        }
        if (Fingerprint(definition) != fingerprint)
        {
            throw AgentSubagents.Unavailable(name, "pins a built-in definition that no longer matches its fingerprint.");
        }
        return definition;
    }

    internal AgentDefinitionSnapshot ResolvePin(PinnedSubagent pin)
    {
        GetPin(pin.FunctionName, pin.AgentId, pin.Revision, pin.BuiltInFingerprint);
        return Snapshot(pin.AgentId, pin.Revision, pin.Tools);
    }

    internal AgentSubagentState DescribePin(PinnedSubagent pin)
    {
        try
        {
            var definition = GetPin(pin.FunctionName, pin.AgentId, pin.Revision, pin.BuiltInFingerprint);
            var status = UpdateVersion(definition) is not null ? AgentSubagentStatus.UpdateAvailable : AgentSubagentStatus.Current;
            return new(pin.Draft(), definition.Title, status, []);
        }

        internal string? UpdateVersion(BuiltInAgentDefinition definition)
        {
            if (NumericVersion(definition.Version) is not { } current)
            {
                return null;
            }
            return _definitions.Values.Where(candidate => candidate.Id == definition.Id)
                .Select(candidate => (candidate.Version, Rank: NumericVersion(candidate.Version)))
                .Where(candidate => candidate.Rank > current)
                .OrderByDescending(candidate => candidate.Rank)
                .ThenBy(candidate => candidate.Version, StringComparer.Ordinal)
                .Select(candidate => candidate.Version)
                .FirstOrDefault();
        }

        // Arbitrary version identifiers remain pinnable but have no implied ordering.
        private static Version? NumericVersion(string value)
        {
            var number = value.StartsWith('v') ? value[1..] : value;
            return number.Length > 0 && number.All(c => char.IsAsciiDigit(c) || c == '.')
                && Version.TryParse(number.Contains('.') ? number : number + ".0", out var version)
                ? new Version(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0)) : null;
        }
        catch (JobFailedException error) when (error.ErrorCode == AgentSubagents.UnavailableCode)
        {
            return new(pin.Draft(), null, AgentSubagentStatus.NeedsReview, []) { Unavailable = true };
        }
    }

    internal void RequireAvailablePin(AgentSubagentSnapshot pin)
    {
        var definition = pin.Definition;
        GetPin(pin.FunctionName, definition.Id, definition.Revision, definition.BuiltInFingerprint);
        try
        {
            Validate(definition);
        }
        catch (JobFailedException error) when (error.ErrorCode is "agent_definition_changed" or "agent_definition_sources")
        {
            throw AgentSubagents.Unavailable(pin.FunctionName, "no longer matches the saved built-in definition and sources.");
        }
    }

    /// <summary>Checks a saved snapshot against its built-in definition, which it returns; private agents return null.</summary>
    public BuiltInAgentDefinition? Validate(AgentDefinitionSnapshot snapshot)
    {
        if (snapshot.BuiltInTitle is null)
        {
            return null;
        }
        var definition = Get(snapshot.Id, snapshot.Revision);
        if (definition.Instructions != snapshot.Instructions || definition.Title != snapshot.BuiltInTitle
            || Fingerprint(definition) != snapshot.BuiltInFingerprint || definition.CardOutput != snapshot.CardOutput)
        {
            throw new JobFailedException("agent_definition_changed",
                "This built-in agent changed without a new version. Ask the operator to publish a new version.");
        }
        if (snapshot.Tools.Any(selected => selected.AllowImages))
        {
            throw new JobFailedException("agent_definition_sources", "Built-in agents can't view images. Copy the agent to allow them.");
        }
        if (snapshot.Tools.Any(selected => !definition.Tools.Any(tool => tool.Id == selected.Id))
            || definition.Tools.Any(tool => tool.Required && !snapshot.Tools.Any(selected => selected.Id == tool.Id)))
        {
            throw new JobFailedException("agent_definition_sources",
                "Choose the required sources listed for this agent version.");
        }
        if (snapshot.Tools.Length < definition.MinimumSources)
        {
            throw new JobFailedException("agent_definition_sources", definition.MinimumSources == 1
                ? $"Choose at least one source for {definition.Title}."
                : $"Choose at least {definition.MinimumSources} sources for {definition.Title}.");
        }
        return definition;
    }

    internal static string Fingerprint(BuiltInAgentDefinition definition) =>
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
