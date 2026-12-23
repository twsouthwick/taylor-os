using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Services;

namespace TayOs.Agents;

internal sealed class BuiltInAgents(BuiltInAgentCatalog definitions, AgentRunToolBindings tools,
    AgentRunService runs, AgentSourceChoices choices, AgentWorkflows workflows) : IBuiltInAgents
{
    public async Task<BuiltInAgentsPage> LoadAsync(CancellationToken ct)
    {
        var catalog = tools.Catalog().ToDictionary(tool => tool.Id, StringComparer.Ordinal);
        var availableByScope = new Dictionary<Type, IReadOnlyList<BuiltInSourceOption>>();
        var cards = new List<BuiltInAgentCard>();
        foreach (var definition in definitions.Definitions)
        {
            var sources = new List<BuiltInSourceChoice>();
            foreach (var requirement in definition.Tools)
            {
                sources.Add(await choices.DescribeAsync(requirement, catalog.GetValueOrDefault(requirement.Id), availableByScope, ct));
            }
            cards.Add(new(definition.Id, definition.Version, definition.Title, definition.Description, sources,
                definition.Id == DailyBriefing.Id && definition.Version == DailyBriefing.Version ? 1 : 0)
            {
                StartsOutsideCatalog = workflows.Find(definition.Id) is not null
            });
        }
        return new(cards, await choices.BlockerAsync(ct));
    }

    public async Task<BuiltInAgentStart> StartAsync(string id, string version,
        IReadOnlyDictionary<string, string> selections, bool approved, CancellationToken ct)
    {
        if (!approved)
        {
            return new(null, "Confirm what can be sent to hosted Copilot before starting.");
        }
        if (await choices.BlockerAsync(ct) is { } blocked)
        {
            return new(null, blocked);
        }
        try
        {
            var definition = definitions.Get(id, version);
            var catalog = tools.Catalog().ToDictionary(tool => tool.Id, StringComparer.Ordinal);
            var targets = new List<AgentRunToolSelection>();
            foreach (var (toolId, value) in selections)
            {
                if (!definition.Tools.Any(tool => tool.Id == toolId))
                {
                    return new(null, "Choose only sources listed for this agent version.");
                }

                var tool = catalog.GetValueOrDefault(toolId) ?? throw AgentRunToolBindings.ToolUnavailable();
                targets.Add(new(toolId, await choices.ResolveAsync(tool, value, ct)));
            }

            var snapshot = definitions.Snapshot(id, version, [.. targets]);
            return new(await runs.StartAsync(Guid.NewGuid().ToString("N"), snapshot, AgentRunTrigger.Manual, approved, ct), null);
        }
        catch (JobFailedException error)
        {
            return new(null, error.UserMessage);
        }
    }
}

internal sealed class AgentSourceChoices(IOptionsMonitor<AgentRunOptions> options, IServiceProvider services)
{
    private const string NotInstalled = "This tool is not installed.";
    private const string CheckSource = "Check the source key and its permissions.";

    public Task<string?> BlockerAsync(CancellationToken ct) => Task.FromResult(options.CurrentValue.AllowHostedInference
        ? null : AgentRunJobHandler.InferenceDisabled().UserMessage);

    public async Task<AgentRunTarget> ResolveAsync(AgentToolRegistration tool, string value, CancellationToken ct)
    {
        var scope = Scope(tool);
        AgentRunTarget? target = null;
        if (scope?.IsNamed == true)
        {
            if (value is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl))
            {
                target = new AgentNamedTarget(value);
            }
        }
        else if ((await AvailableAsync(tool.ResourceType, ct)).Any(option => option.Value == value && !option.Disabled))
        {
            target = AgentTargetValues.ParseListed(tool.ResourceType, value);
        }
        return target ?? throw new JobFailedException("agent_target_access",
            $"{Label(tool, scope)}: this source is no longer available. {scope?.Missing ?? CheckSource}");
    }

    public AgentToolScopeProvider? Scope(AgentToolRegistration tool) =>
        services.GetKeyedService<AgentToolScopeProvider>(tool.ResourceType);

    public async Task<IReadOnlyList<BuiltInSourceOption>> AvailableAsync(Type resourceType, CancellationToken ct) =>
        services.GetKeyedService<AgentToolScopeProvider>(resourceType) is { IsNamed: false } scope
            ? [.. (await scope.ListAsync(ct)).Select(option => new BuiltInSourceOption(option.Value, option.Label) { Disabled = option.Disabled })]
            : [];

    public async Task<BuiltInSourceChoice> DescribeAsync(BuiltInAgentTool requirement, AgentToolRegistration? tool,
        Dictionary<Type, IReadOnlyList<BuiltInSourceOption>> cache, CancellationToken ct)
    {
        if (tool is null)
        {
            return new(requirement.Id, requirement.UnavailableLabel ?? requirement.Id, "", requirement.Required, [], NotInstalled);
        }
        if (!cache.TryGetValue(tool.ResourceType, out var available))
        {
            cache[tool.ResourceType] = available = await AvailableAsync(tool.ResourceType, ct);
        }
        var scope = Scope(tool);
        return new(tool.Id, Label(tool, scope), tool.Description, requirement.Required, available, Missing(scope, available), scope?.IsNamed == true);
    }

    internal static string Label(AgentToolRegistration tool, AgentToolScopeProvider? scope) => scope?.ToolLabel ?? tool.Id;
    internal static string? Missing(AgentToolScopeProvider? scope, IReadOnlyList<BuiltInSourceOption> available) =>
        scope?.IsNamed != true && available.All(option => option.Disabled) ? scope?.Missing ?? CheckSource : null;
}

internal static class BuiltInAgentsRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddBuiltInAgents()
        {
            builder.Builder.Services.TryAddScoped<AgentSourceChoices>();
            builder.Builder.Services.TryAddScoped<IBuiltInAgents, BuiltInAgents>();
            return builder;
        }
    }
}
