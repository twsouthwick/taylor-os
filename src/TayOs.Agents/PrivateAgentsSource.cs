using TayOs.Services;

namespace TayOs.Agents;

internal sealed class PrivateAgents(PrivateAgentStore store, AgentRunToolBindings tools, AgentSourceChoices choices,
    BuiltInAgentCatalog builtIns, AgentRunService runs) : IPrivateAgents
{
    public Task<PrivateAgentsPage> LoadAsync(CancellationToken ct) => ShowErrorsAsync(() => LoadCoreAsync(ct));

    private async Task<PrivateAgentsPage> LoadCoreAsync(CancellationToken ct)
    {
        var catalog = tools.Catalog();
        var options = new Dictionary<Type, IReadOnlyList<BuiltInSourceOption>>();
        var toolChoices = new List<PrivateAgentToolChoice>();
        foreach (var tool in catalog)
        {
            if (!options.TryGetValue(tool.ResourceType, out var available))
            {
                options.Add(tool.ResourceType, available = await choices.AvailableAsync(tool.ResourceType, ct));
            }
            var scope = choices.Scope(tool);
            toolChoices.Add(new(tool.Id, AgentSourceChoices.Label(tool, scope), tool.Description, scope?.ScopeLabel ?? tool.ResourceType.Name,
                available, scope?.IsNamed == true, AgentSourceChoices.Missing(scope, available))
            {
                ImageOptIn = tool.ImageOptIn
            });
        }

        var byId = toolChoices.ToDictionary(tool => tool.Id, StringComparer.Ordinal);
        var cards = new List<PrivateAgentCard>();
        foreach (var agent in await store.ListAsync(ct))
        {
            var unavailable = new List<string>();
            if (!agent.Archived)
            {
                foreach (var savedTool in agent.Configuration.Tools)
                {
                    if (savedTool.Target is { } target && (!byId.TryGetValue(savedTool.Id, out var tool)
                        || !await AvailableAsync(tool, target, ct)))
                    {
                        unavailable.Add(savedTool.Id);
                    }
                }
            }
            cards.Add(new(new(agent.Id, agent.Revision, agent.Configuration.Title, agent.Configuration.Instructions,
                [.. agent.Configuration.Tools.Select(tool => new PrivateAgentToolDraft(tool.Id, tool.Required,
                    tool.Target is { } selected ? AgentTargetValues.Value(selected) : null) { AllowImages = tool.AllowImages })])
            {
                CardOutput = agent.Configuration.CardOutput
            }, agent.Archived, unavailable));
        }
        return new(cards, toolChoices, await choices.BlockerAsync(ct));
    }

    public Task<PrivateAgentDraft> PrepareCopyAsync(BuiltInAgentCopy copy, CancellationToken ct) => ShowErrorsAsync(() =>
    {
        ct.ThrowIfCancellationRequested();
        var definition = builtIns.Get(copy.Id, copy.Version);
        var installed = tools.Catalog().Select(tool => tool.Id).ToHashSet(StringComparer.Ordinal);
        return Task.FromResult(new PrivateAgentDraft(null, null, definition.Title, definition.Instructions,
            [.. definition.Tools.Where(tool => installed.Contains(tool.Id)).Select(tool => new PrivateAgentToolDraft(tool.Id, tool.Required,
                copy.Sources.GetValueOrDefault(tool.Id)))])
        {
            CardOutput = definition.CardOutput
        });
    });

    public Task SaveAsync(PrivateAgentDraft draft, CancellationToken ct) => ShowErrorsAsync(async () =>
    {
        await SaveCoreAsync(draft, ct);
        return true;
    });

    private async Task SaveCoreAsync(PrivateAgentDraft draft, CancellationToken ct)
    {
        var name = draft.Title.Trim();
        if (name.Length is 0 or > 160 || name.Any(char.IsControl))
        {
            throw Invalid("Enter a name between 1 and 160 characters without control characters.");
        }
        if (string.IsNullOrWhiteSpace(draft.Instructions) || draft.Instructions.Length > 16_000)
        {
            throw Invalid("Enter instructions of at most 16,000 characters.");
        }
        if (draft.Tools.Count > 16 || draft.Tools.Select(tool => tool.Id).Distinct(StringComparer.Ordinal).Count() != draft.Tools.Count)
        {
            throw Invalid("Choose up to 16 different tools.");
        }
        var catalog = tools.Catalog().ToDictionary(tool => tool.Id, StringComparer.Ordinal);
        var configuration = new List<PrivateAgentTool>();
        foreach (var selected in draft.Tools)
        {
            if (!catalog.TryGetValue(selected.Id, out var tool))
            {
                throw Invalid("A selected tool is no longer installed. Remove it before saving.");
            }
            if (selected.AllowImages && tool.ImageOptIn is null)
            {
                throw Invalid("A selected tool can't return images. Turn off image access for it before saving.");
            }
            AgentRunTarget? target = null;
            var scope = choices.Scope(tool);
            if (!string.IsNullOrEmpty(selected.Source))
            {
                if (scope?.IsNamed == true && selected.Source.Contains("://", StringComparison.Ordinal))
                {
                    throw Invalid("Enter a plugin source key, not an endpoint.");
                }
                target = await choices.ResolveAsync(tool, selected.Source, ct);
                if (!AgentRunInput.IsValidTarget(target))
                {
                    throw Invalid("The selected source configuration is invalid.");
                }
                await tools.ValidateSelectionAsync(new(tool.Id, target) { AllowImages = selected.AllowImages }, ct);
            }
            else if (selected.Required)
            {
                throw Invalid($"Choose a source for {AgentSourceChoices.Label(tool, scope)} or make the tool optional.");
            }
            configuration.Add(new(tool.Id, selected.Required, target) { AllowImages = selected.AllowImages });
        }
        await store.SaveAsync(draft.Id, draft.Revision, new(name, draft.Instructions, [.. configuration])
        {
            CardOutput = draft.CardOutput
        }, ct);
    }

    public Task ArchiveAsync(Guid id, int revision, CancellationToken ct) => ShowErrorsAsync(async () =>
    {
        await store.ArchiveAsync(id, revision, ct);
        return true;
    });

    public Task<Guid> StartAsync(Guid id, int revision, bool approved, CancellationToken ct) => ShowErrorsAsync(async () =>
    {
        if (!approved)
        {
            throw Invalid("Confirm what can be sent to hosted Copilot before starting.");
        }
        if (await choices.BlockerAsync(ct) is { } blocker)
        {
            throw Invalid(blocker);
        }
        var snapshot = await store.ReadForStartAsync(id, ct);
        if (snapshot.Revision != revision.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            throw PrivateAgentStore.Stale();
        }
        return await runs.StartAsync(Guid.NewGuid().ToString("N"), snapshot, AgentRunTrigger.Manual, approved, ct);
    });

    private async Task<bool> AvailableAsync(PrivateAgentToolChoice tool, AgentRunTarget target, CancellationToken ct)
    {
        if (!tool.IsNamed && !tool.Options.Any(option => option.Value == AgentTargetValues.Value(target)))
        {
            return false;
        }
        try
        {
            await tools.ValidateSelectionAsync(new(tool.Id, target), ct);
            return true;
        }
        catch (JobFailedException)
        {
            return false;
        }
    }

    private static JobFailedException Invalid(string message) => new("agent_definition_invalid", message);

    private static async Task<T> ShowErrorsAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (JobFailedException error)
        {
            throw new PrivateAgentException(error.UserMessage ?? "The private agent operation failed.");
        }
    }
}
