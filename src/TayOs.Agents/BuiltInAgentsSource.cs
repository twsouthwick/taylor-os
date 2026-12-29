using Microsoft.Extensions.Options;
using TayOs.Services;

namespace TayOs.Agents;

internal sealed class BuiltInAgents(BuiltInAgentCatalog definitions, AgentRunToolBindings tools,
    AgentRunService runs, AgentSourceChoices choices, AgentWorkflows workflows, ITayOsUser user,
    IOwnerChangePublisher changes) : IBuiltInAgents
{
    public async Task<BuiltInAgentsPage> LoadAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var hidden = await db.Set<HiddenBuiltInAgent>().Select(row => row.AgentId).ToHashSetAsync(ct);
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
                definition.MinimumSources)
            {
                StartsOutsideCatalog = workflows.Find(definition.Id) is not null,
                Hidden = hidden.Contains(definition.Id),
                Fingerprint = BuiltInAgentCatalog.Fingerprint(definition),
                UpdateVersion = definitions.UpdateVersion(definition)
            });
        }
        return new(cards, await choices.BlockerAsync(ct));
    }

    public async Task<string?> SetHiddenAsync(string id, string version, bool hidden, CancellationToken ct)
    {
        try
        {
            definitions.Get(id, version);
        }
        catch (JobFailedException error)
        {
            return error.UserMessage;
        }
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var owner = locked.Db.RequiredOwnerId;
        var rows = locked.Db.Set<HiddenBuiltInAgent>();
        var existing = await rows.SingleOrDefaultAsync(row => row.AgentId == id, ct);
        if (hidden == (existing is not null))
        {
            return null;
        }
        if (existing is null)
        {
            rows.Add(new() { OwnerId = owner, AgentId = id });
        }
        else
        {
            rows.Remove(existing);
        }
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(owner, ChangeTopic.AgentDefinitions);
        return null;
    }

    public async Task<BuiltInAgentStart> StartAsync(string id, string version,
        IReadOnlyDictionary<string, string> selections, bool approved, CancellationToken ct)
    {
        if (!approved)
        {
            return new(null, "Confirm what can be sent to the hosted AI service before starting.");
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

internal sealed class AgentSourceChoices(IOptionsMonitor<AgentRunOptions> options, ITayOsUser user)
{
    private const string NotInstalled = "This tool is not installed.";
    private const string CheckSource = "Check the source key and its permissions.";

    public Task<string?> BlockerAsync(CancellationToken ct) => Task.FromResult(options.CurrentValue.AllowHostedInference
        ? null : AgentRunJobHandler.InferenceDisabled().UserMessage);

    public async Task<AgentRunTarget> ResolveAsync(AgentToolRegistration tool, string value, CancellationToken ct)
    {
        var scope = Scope(tool);
        var selectable = scope?.IsNamed == true
            ? value is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)
            : (await AvailableAsync(tool.ResourceType, ct)).Any(option => option.Value == value && !option.Disabled);
        var target = selectable ? AgentTargetValues.Parse(tool.ResourceType, value) : null;
        return target ?? throw new JobFailedException("agent_target_access",
            $"{Label(tool, scope)}: this source is no longer available. {scope?.Missing ?? CheckSource}");
    }

    public AgentToolScopeProvider? Scope(AgentToolRegistration tool) =>
        UserAgents.Of(user).Scope(tool.ResourceType);

    public async Task<IReadOnlyList<BuiltInSourceOption>> AvailableAsync(Type resourceType, CancellationToken ct) =>
        UserAgents.Of(user).Scope(resourceType) is { IsNamed: false } scope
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

    internal async Task<AgentApprovalNode[]> DescribeNodesAsync(IReadOnlyList<AgentSourceSelectionNode> nodes,
        IReadOnlyDictionary<string, AgentToolRegistration> catalog, Dictionary<Type, IReadOnlyList<BuiltInSourceOption>> cache,
        CancellationToken ct)
    {
        var result = new List<AgentApprovalNode>(nodes.Count);
        foreach (var node in nodes)
        {
            var sources = new List<AgentSelectedSource>(node.Tools.Length);
            foreach (var selection in node.Tools)
            {
                if (!catalog.TryGetValue(selection.Id, out var tool))
                {
                    sources.Add(new(selection.Id, selection.Id, NotInstalled));
                    continue;
                }
                if (!cache.TryGetValue(tool.ResourceType, out var available))
                {
                    cache.Add(tool.ResourceType, available = await AvailableAsync(tool.ResourceType, ct));
                }
                var scope = Scope(tool);
                var value = AgentTargetValues.Value(selection.Target);
                var label = scope?.IsNamed == true ? value
                    : available.FirstOrDefault(option => option.Value == value)?.Label ?? "Saved source unavailable";
                sources.Add(new(tool.Id, Label(tool, scope), label));
            }
            result.Add(new(node.Path, node.Title, node.Revision, sources));
        }
        return [.. result];
    }

    internal static string Label(AgentToolRegistration tool, AgentToolScopeProvider? scope) => scope?.ToolLabel ?? tool.Id;
    internal static string? Missing(AgentToolScopeProvider? scope, IReadOnlyList<BuiltInSourceOption> available) =>
        scope?.IsNamed != true && available.All(option => option.Disabled) ? scope?.Missing ?? CheckSource : null;
}
