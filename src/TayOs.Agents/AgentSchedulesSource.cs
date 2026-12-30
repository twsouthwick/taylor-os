namespace TayOs.Agents;

internal sealed class AgentSchedules(AgentScheduleService schedules, BuiltInAgentCatalog builtIns,
    PrivateAgentService privateAgents, AgentRunToolBindings tools, AgentSourceChoices choices, AgentRunService runs,
    TimeProvider time, AgentWorkflows workflows) : IAgentSchedules
{
    private const int UpcomingCount = 5;
    private const string BuiltInPrefix = "builtin|";

    public Task<AgentSchedulesPage> LoadAsync(CancellationToken ct) => ShowErrorsAsync(async () =>
    {
        var catalog = tools.Catalog().ToDictionary(tool => tool.Id, StringComparer.Ordinal);
        var available = new Dictionary<Type, IReadOnlyList<BuiltInSourceOption>>();
        var agents = new List<ScheduleAgentChoice>();
        foreach (var definition in builtIns.Definitions.Where(definition => workflows.Find(definition.Id) is null))
        {
            var sources = new List<BuiltInSourceChoice>();
            foreach (var requirement in definition.Tools)
            {
                sources.Add(await choices.DescribeAsync(requirement, catalog.GetValueOrDefault(requirement.Id), available, ct));
            }
            agents.Add(new(BuiltInKey(definition.Id, definition.Version), $"{definition.Title} (version {definition.Version})", sources));
        }
        var titles = agents.ToDictionary(agent => agent.Key, agent => agent.Title, StringComparer.Ordinal);
        var privateSources = new Dictionary<string, AgentSourceSelectionNode[]>(StringComparer.Ordinal);
        foreach (var (agent, subagents, nodes) in await privateAgents.ListWithSubagentsAsync(ct))
        {
            var key = agent.Key;
            titles[key] = agent.Configuration.Title + (agent.Archived ? " (archived)" : "");
            if (!agent.Archived)
            {
                agents.Add(new(key, agent.Configuration.Title, [])
                {
                    NeedsReview = subagents.Any(pin => pin.Status == AgentSubagentStatus.NeedsReview),
                    ViewsImages = nodes.Any(node => node.Tools.Any(tool => tool.AllowImages)),
                    Revision = agent.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
                privateSources.Add(key, nodes);
            }
        }

        var now = time.GetUtcNow();
        var cards = new List<AgentScheduleCard>();
        foreach (var schedule in await schedules.ListAsync(ct))
        {
            var key = schedule.AgentVersion is { } version ? BuiltInKey(schedule.AgentId, version) : schedule.AgentId;
            var cron = CronSchedule.TryParse(schedule.CronExpression, schedule.TimeZoneId, out var parsed, out _) ? parsed : null;
            var upcoming = cron is null ? [] : cron.Upcoming(schedule.Enabled && schedule.NextDueUtc is { } next ? next.AddTicks(-1) : now,
                UpcomingCount).Select(CronSchedule.Format).ToArray();
            AgentSourceSelectionNode[] sourceNodes = schedule.AgentVersion is { } builtInVersion && titles.TryGetValue(key, out var title)
                ? [new AgentSourceSelectionNode(AgentSubagents.RootPath, title, builtInVersion, schedule.Sources)]
                : privateSources.GetValueOrDefault(key) ?? [];
            cards.Add(new(new(schedule.Id, schedule.Revision, key, schedule.CronExpression, schedule.TimeZoneId,
                    schedule.Sources.ToDictionary(source => source.Id, source => AgentTargetValues.Value(source.Target))),
                titles.GetValueOrDefault(key) ?? "Unavailable agent", schedule.Enabled, upcoming,
                schedule.LastDispatchedDueUtc is { } last && cron is not null ? CronSchedule.Format(cron.ToLocal(last)) : null,
                schedule.LastJobId, schedule.LastError)
            {
                ApprovalNodes = await choices.DescribeNodesAsync(sourceNodes, catalog, available, ct)
            });
        }
        var zones = TimeZoneInfo.GetSystemTimeZones().Select(zone => zone.Id).Order(StringComparer.Ordinal).ToArray();
        return new AgentSchedulesPage(cards, agents, zones, await choices.BlockerAsync(ct));
    });

    public Task<AgentSchedulePreview> PreviewAsync(string cron, string timeZone, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(CronSchedule.TryParse(cron?.Trim(), timeZone?.Trim(), out var schedule, out var error)
            ? new AgentSchedulePreview([.. schedule!.Upcoming(time.GetUtcNow(), UpcomingCount).Select(CronSchedule.Format)], null)
            : new AgentSchedulePreview([], error));
    }

    public Task SaveAsync(AgentScheduleDraft draft, CancellationToken ct) => ShowErrorsAsync(async () =>
    {
        string agentId;
        string? version = null;
        AgentRunToolSelection[] sources = [];
        if (TryParseBuiltIn(draft.AgentKey, out var builtInId, out var builtInVersion))
        {
            (agentId, version) = (builtInId, builtInVersion);
            var definition = builtIns.Get(agentId, version);
            if (workflows.Find(agentId) is { } workflow)
            {
                throw Invalid($"{workflow.EntryPointMessage} Choose another agent to schedule.");
            }
            var catalog = tools.Catalog().ToDictionary(tool => tool.Id, StringComparer.Ordinal);
            var selected = new List<AgentRunToolSelection>();
            foreach (var (toolId, value) in draft.Sources)
            {
                if (!definition.Tools.Any(tool => tool.Id == toolId))
                {
                    throw Invalid("Choose only sources listed for this agent version.");
                }
                var tool = catalog.GetValueOrDefault(toolId) ?? throw AgentRunToolBindings.ToolUnavailable();
                selected.Add(new(toolId, await choices.ResolveAsync(tool, value, ct)));
            }
            sources = [.. selected];
            builtIns.Snapshot(agentId, version, sources);
        }
        else if (draft.AgentKey.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(draft.AgentKey.AsSpan(SavedPrivateAgent.IdPrefix.Length), "N", out var privateId))
        {
            agentId = (await privateAgents.ReadForStartAsync(privateId, ct)).Id;
        }
        else
        {
            throw Invalid("Choose an agent to schedule.");
        }
        await schedules.SaveAsync(draft.Id, draft.Revision, agentId, version, sources, draft.Cron, draft.TimeZone, ct);
        return true;
    });

    public Task EnableAsync(Guid id, int revision, bool approved, CancellationToken ct, string? agentRevision = null) =>
        ShowErrorsAsync(async () =>
    {
        if (!approved)
        {
            throw Invalid("Confirm what scheduled runs send to the hosted AI service before enabling.");
        }
        if (await choices.BlockerAsync(ct) is { } blocker)
        {
            throw Invalid(blocker);
        }
        var schedule = await schedules.FindAsync(id, ct) ?? throw Invalid("This schedule was removed.");
        if (schedule.Revision != revision)
        {
            throw AgentScheduleService.Stale();
        }
        var snapshot = schedule.AgentVersion is { } version
            ? builtIns.Snapshot(schedule.AgentId, version, schedule.Sources)
            : schedule.AgentId.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal)
                && Guid.TryParseExact(schedule.AgentId.AsSpan(SavedPrivateAgent.IdPrefix.Length), "N", out var privateId)
                ? await privateAgents.ReadForStartAsync(privateId, ct)
                : throw Invalid("This schedule's agent is no longer available.");
        if (schedule.AgentVersion is null && (agentRevision is not null || snapshot.Nodes().Any(node => node.Definition.Tools.Any(tool => tool.AllowImages)))
            && agentRevision != snapshot.Revision)
        {
            // The owner approved what they saw; image access added since then needs a fresh review.
            throw PrivateAgentService.Stale();
        }
        await schedules.EnableAsync(id, revision, new(snapshot, await runs.AuthorizeAsync(snapshot, ct)),
            privateAgents.RequireAvailableAsync, ct);
        return true;
    });

    public Task PauseAsync(Guid id, int revision, CancellationToken ct) => ShowErrorsAsync(async () =>
    {
        await schedules.PauseAsync(id, revision, ct);
        return true;
    });

    public Task RemoveAsync(Guid id, int revision, CancellationToken ct) => ShowErrorsAsync(async () =>
    {
        await schedules.DeleteAsync(id, revision, ct);
        return true;
    });

    private static string BuiltInKey(string id, string version) => BuiltInPrefix + id + "|" + version;

    private static bool TryParseBuiltIn(string key, out string id, out string version)
    {
        id = version = "";
        if (!key.StartsWith(BuiltInPrefix, StringComparison.Ordinal))
        {
            return false;
        }
        var rest = key[BuiltInPrefix.Length..];
        var separator = rest.LastIndexOf('|');
        if (separator <= 0 || separator == rest.Length - 1)
        {
            return false;
        }
        (id, version) = (rest[..separator], rest[(separator + 1)..]);
        return true;
    }

    private static JobFailedException Invalid(string message) => new("agent_schedule_invalid", message);

    private static async Task<T> ShowErrorsAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (JobFailedException error)
        {
            throw new AgentScheduleException(error.UserMessage ?? "The schedule operation failed.");
        }
    }
}
