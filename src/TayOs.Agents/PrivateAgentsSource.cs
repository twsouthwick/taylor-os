using TayOs.Services;

namespace TayOs.Agents;

internal sealed class PrivateAgents(PrivateAgentService store, AgentRunToolBindings tools, AgentSourceChoices choices,
    BuiltInAgentCatalog builtIns, AgentRunService runs, AgentDefinitionReviews reviews, IBuiltInAgents builtInAgents,
    AgentScheduleService schedules) : IPrivateAgents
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
        var registrations = catalog.ToDictionary(tool => tool.Id, StringComparer.Ordinal);
        var cards = new List<PrivateAgentCard>();
        foreach (var (agent, subagents, sourceNodes) in await store.ListWithSubagentsAsync(ct))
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
                CardOutput = agent.Configuration.CardOutput,
                Subagents = [.. subagents.Select(node => node.Reference)]
            }, agent.Archived, unavailable)
            {
                Subagents = subagents,
                ApprovalNodes = await choices.DescribeNodesAsync(sourceNodes, registrations, options, ct),
                ViewsImages = sourceNodes.Any(node => node.Tools.Any(tool => tool.AllowImages))
            });
        }
        var builtInPage = await builtInAgents.LoadAsync(ct);
        var activeTitles = cards.Where(card => !card.Archived)
            .ToDictionary(card => Key(card), card => card.Draft.Title, StringComparer.Ordinal);
        var savedReferences = cards.Where(card => !card.Archived)
            .SelectMany(card => DescendantKeys(card.Subagents).Select(key => (Subagent: key, Parent: Key(card))));
        var scheduledReferences = (await schedules.ListAsync(ct))
            .Where(schedule => schedule.Run is not null && activeTitles.ContainsKey(schedule.AgentId))
            .SelectMany(schedule => schedule.Run!.Definition.Descendants()
                .Select(node => (Subagent: node.Definition.Id, Parent: schedule.AgentId)));
        var dependents = savedReferences.Concat(scheduledReferences).Distinct()
            .ToLookup(pair => pair.Subagent, pair => activeTitles[pair.Parent], StringComparer.Ordinal);
        return new([.. cards.Select(card => card with
        {
            ArchiveDependents = [.. dependents[Key(card)].Order(StringComparer.Ordinal)]
        })], toolChoices, builtInPage.RunBlocked) { BuiltInAgents = builtInPage.Agents };
    }

    private static string Key(PrivateAgentCard card) => $"{SavedPrivateAgent.IdPrefix}{card.Draft.Id:N}";

    private static IEnumerable<string> DescendantKeys(IReadOnlyList<AgentSubagentState> pins)
    {
        foreach (var pin in pins.Where(pin => pin.Reference.BuiltInFingerprint is null))
        {
            yield return pin.Reference.AgentId;
            foreach (var descendant in DescendantKeys(pin.Subagents)) yield return descendant;
        }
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
            CardOutput = draft.CardOutput,
            Subagents = await ResolveSubagentsAsync(draft.Subagents, catalog, ct)
        }, ct);
    }

    private async Task<PinnedSubagent[]> ResolveSubagentsAsync(IReadOnlyList<AgentSubagentDraft> drafts,
        IReadOnlyDictionary<string, AgentToolRegistration> catalog, CancellationToken ct)
    {
        if (drafts.Count > AgentSubagents.MaxDirect)
        {
            throw new PrivateAgentException($"An agent can have at most {AgentSubagents.MaxDirect} direct subagents.")
                { SubagentIndex = AgentSubagents.MaxDirect };
        }
        var pins = new List<PinnedSubagent>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var draft in drafts)
        {
            try
            {
                pins.Add(await ResolvePinAsync(draft));
            }
            catch (JobFailedException error)
            {
                throw new PrivateAgentException(error.UserMessage ?? "This subagent couldn't be saved.") { SubagentIndex = pins.Count };
            }
        }
        return [.. pins];

        async Task<PinnedSubagent> ResolvePinAsync(AgentSubagentDraft? draft)
        {
            if (draft is null)
            {
                throw AgentSubagents.Invalid("Choose a target for each subagent.");
            }
            if (AgentSubagents.CheckLink(draft.FunctionName, draft.Description, names) is { } error)
            {
                throw AgentSubagents.Invalid(error);
            }
            if (!AgentRunInput.IsReference(draft.AgentId, 128) || !AgentRunInput.IsReference(draft.Revision, 128)
                || draft.Sources is null)
            {
                throw AgentSubagents.Invalid($"Choose a pinned definition for '{draft.FunctionName}'.");
            }
            if (draft.AgentId.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal))
            {
                if (!AgentSubagents.TryParsePrivatePin(draft.AgentId, draft.Revision, out _)
                    || draft.BuiltInFingerprint is not null || draft.Sources.Count != 0)
                {
                    throw AgentSubagents.Invalid($"Choose a private revision for '{draft.FunctionName}' without separate sources.");
                }
                return new(draft.FunctionName, draft.Description, draft.AgentId, draft.Revision, null, []);
            }

            var definition = builtIns.GetPin(draft.FunctionName, draft.AgentId, draft.Revision, draft.BuiltInFingerprint);
            if (draft.Sources.Count > definition.Tools.Length
                || draft.Sources.Keys.Any(id => !definition.Tools.Any(tool => tool.Id == id)))
            {
                throw AgentSubagents.Invalid($"Choose only sources listed for the pinned version of '{draft.FunctionName}'.");
            }
            var selections = new List<AgentRunToolSelection>();
            foreach (var requirement in definition.Tools)
            {
                if (draft.Sources.TryGetValue(requirement.Id, out var source))
                {
                    if (string.IsNullOrEmpty(source))
                    {
                        throw AgentSubagents.Invalid($"Choose a source for '{draft.FunctionName}'.");
                    }
                    var tool = catalog.GetValueOrDefault(requirement.Id) ?? throw AgentRunToolBindings.ToolUnavailable();
                    if (choices.Scope(tool)?.IsNamed == true && source.Contains("://", StringComparison.Ordinal))
                    {
                        throw AgentSubagents.Invalid($"Enter a plugin source key, not an endpoint, for '{draft.FunctionName}'.");
                    }
                    var target = await choices.ResolveAsync(tool, source, ct);
                    if (!AgentRunInput.IsValidTarget(target))
                    {
                        throw AgentSubagents.Invalid($"A selected source for '{draft.FunctionName}' is invalid.");
                    }
                    var selection = new AgentRunToolSelection(tool.Id, target);
                    await tools.ValidateSelectionAsync(selection, ct);
                    selections.Add(selection);
                }
            }
            return new(draft.FunctionName, draft.Description, draft.AgentId, draft.Revision, draft.BuiltInFingerprint, [.. selections]);
        }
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
            throw Invalid("Confirm what can be sent to the hosted AI service before starting.");
        }
        if (await choices.BlockerAsync(ct) is { } blocker)
        {
            throw Invalid(blocker);
        }
        var snapshot = await store.ReadForStartAsync(id, ct);
        if (snapshot.Revision != revision.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            throw PrivateAgentService.Stale();
        }
        return await runs.StartAsync(Guid.NewGuid().ToString("N"), snapshot, AgentRunTrigger.Manual, approved, ct);
    });

    public Task<PrivateAgentReview> ReviewAsync(PrivateAgentDraft draft, bool approved, CancellationToken ct) =>
        ShowErrorsAsync(() => reviews.RequestAsync(draft, approved, ct));

    public Task<PrivateAgentReview?> ReadReviewAsync(Guid id, CancellationToken ct) =>
        ShowErrorsAsync(() => reviews.ReadAsync(id, ct));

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
