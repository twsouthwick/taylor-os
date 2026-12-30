using TayOs.Testing.Fakes;

namespace TayOs.Tests.Unit;

/// <summary>Saves and starts private agents and their pinned subagent trees through the owner's agent features.</summary>
internal static class PrivateAgentRuns
{
    public const string DelegatedTask = "Synthetic private task\nwith another line.";
    public const string DelegatedOutput = "Synthetic private reply";

    public static string Instructions(string title) => $"Pinned instructions for {title}.";

    public static PrivateAgentToolDraft Tool(string toolId, AgentToolResource resource, bool allowImages = false) =>
        new(toolId, true, TestSources.Value(resource)) { AllowImages = allowImages };

    /// <summary>Saves a private agent that pins each saved child under its function name, and returns its saved draft.</summary>
    public static async Task<PrivateAgentDraft> SaveAsync(TayOsTestHost.OpenedUser user, string title, PrivateAgentToolDraft[] tools,
        params (string Name, PrivateAgentDraft Agent)[] children)
    {
        await user.Agents.PrivateAgents.SaveAsync(new PrivateAgentDraft(null, null, title, Instructions(title), tools)
        {
            Subagents = [.. children.Select(child => new AgentSubagentDraft(child.Name, "Focus on the pinned task.",
                $"private:{child.Agent.Id:N}", child.Agent.Revision!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)))]
        }, default);
        return (await user.Agents.PrivateAgents.LoadAsync(default)).Agents.Single(card => card.Draft.Title == title).Draft;
    }

    /// <summary>
    /// Queues one run of <paramref name="agent"/> with the source approval the owner gives when enabling its schedule.
    /// A manual start's admission compares the saved tree in the owner transaction, which PostgreSQL tests cover, so these
    /// runs come from the schedule's next due slot instead and the job queue keeps its approved input as saved.
    /// </summary>
    public static async Task<Guid> StartAsync(AgentUnitHost test, TayOsTestHost host, TayOsTestHost.OpenedUser user, AgentJobs jobs,
        PrivateAgentDraft agent)
    {
        var schedules = user.Agents.Schedules;
        var key = $"private:{agent.Id!.Value:N}";
        await schedules.SaveAsync(new(null, null, key, "* * * * *", "UTC", new Dictionary<string, string>()), default);
        var draft = (await schedules.LoadAsync(default)).Schedules.Single(card => card.Draft.AgentKey == key).Draft;
        await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, true, default,
            agent.Revision!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        jobs.Admit = false;
        test.Time.Advance(TimeSpan.FromMinutes(1));
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);
        // The scheduler opened and disposed its own user; the run belongs to the test's user and chat client.
        jobs.User = user;
        var card = (await schedules.LoadAsync(default)).Schedules.Single(card => card.Draft.AgentKey == key);
        return card.Error is null && jobs.Queued.Count > 0
            ? jobs.Queued[^1]
            : throw new InvalidOperationException(card.Error ?? "The schedule didn't queue a run.");
    }

    public static bool IsNode(ChatOptions? options, string title) =>
        options?.Instructions?.EndsWith(Instructions(title), StringComparison.Ordinal) == true;

    public static AIFunction Function(ChatOptions? options, string name) =>
        options!.Tools!.OfType<AIFunction>().Single(tool => tool.Name == name);

    public static ValueTask<object?> DelegateAsync(AIFunction function, CancellationToken ct = default) =>
        function.InvokeAsync(new() { ["task"] = DelegatedTask }, ct);
}
