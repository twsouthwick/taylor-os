using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentRunHistoryTests
{
    private static readonly BuiltInAgentDefinition Agent = AgentUnitHost.Agent;

    [Fact]
    public async Task ACompletedRunShowsItsResultAndCanNoLongerBeCancelled()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, new ScriptedChatClient("The good result."));
        var run = await StartAsync(user);
        await jobs.RunAsync(run);

        // Act
        var detail = await user.Agents.History.ReadAsync(run, default);

        // Assert
        Assert.NotNull(detail);
        Assert.Equal((Agent.Title, Agent.Version, "Manual", WorkItemStatus.Completed),
            (detail.Run.Definition, detail.Run.Revision, detail.Run.Trigger, detail.Run.Status));
        Assert.Equal(("The good result.", Agent.Version), (detail.Result!.Text, detail.Result.Revision));
        Assert.False(await user.Agents.History.CancelAsync(run, default));
    }

    [Fact]
    public async Task AFailedRunShowsTheLastSuccessfulResultOfTheSameAgent()
    {
        // Arrange
        var later = Agent with { Version = "2" };
        var other = Agent with { Id = "test.other", Title = "Other agent" };
        var test = new AgentUnitHost { BuiltIns = [Agent, later, other] };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host,
            new ScriptedChatClient("The good result.", "Another agent's result.", new InvalidOperationException("Synthetic outage.")));
        await RunAsync(test, jobs, await StartAsync(user));
        await RunAsync(test, jobs, await StartAsync(user, other));
        var failed = await StartAsync(user, later);
        await RunAsync(test, jobs, failed);

        // Act
        var detail = await user.Agents.History.ReadAsync(failed, default);

        // Assert
        Assert.NotNull(detail);
        Assert.Equal(("2", "Manual", WorkItemStatus.Failed), (detail.Run.Revision, detail.Run.Trigger, detail.Run.Status));
        Assert.Contains("Copilot couldn't complete this job.", detail.Run.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic outage", detail.Run.Message, StringComparison.Ordinal);
        Assert.Null(detail.Result);
        Assert.Equal((Agent.Version, "The good result."), (detail.LastSuccessful!.Revision, detail.LastSuccessful.Text));
    }

    [Fact]
    public async Task CancellingAQueuedRunStopsItAndKeepsTheLastSuccessfulResult()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, new ScriptedChatClient("The good result."));
        await jobs.RunAsync(await StartAsync(user));
        var queued = await StartAsync(user);

        // Act
        var cancelled = await user.Agents.History.CancelAsync(queued, default);

        // Assert
        Assert.True(cancelled);
        var detail = (await user.Agents.History.ReadAsync(queued, default))!;
        Assert.Equal(WorkItemStatus.Cancelled, detail.Run.Status);
        Assert.Null(detail.Result);
        Assert.Equal("The good result.", detail.LastSuccessful!.Text);
    }

    [Fact]
    public async Task AnotherOwnerCannotListReadOrCancelARun()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (alice, _) = await test.OpenAsync(host);
        var (bob, _) = await test.OpenAsync(host);
        var run = await StartAsync(alice);

        // Act
        var cancelled = await bob.Agents.History.CancelAsync(run, default);

        // Assert
        Assert.False(cancelled);
        Assert.Empty((await bob.Agents.History.ListAsync(null, default)).Runs);
        Assert.Null(await bob.Agents.History.ReadAsync(run, default));
        Assert.Equal(WorkItemStatus.Queued, Assert.Single((await alice.Agents.History.ListAsync(null, default)).Runs).Status);
    }

    [Fact]
    public async Task HistoryListsTheNewestRunsFirstAndPagesAfterFifty()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host);
        var runs = new List<Guid>();
        for (var i = 0; i < 51; i++)
        {
            runs.Add(await StartAsync(user));
        }
        var first = await user.Agents.History.ListAsync(null, default);

        // Act
        var second = await user.Agents.History.ListAsync(first.NextCursor, default);

        // Assert
        Assert.Equal(runs.AsEnumerable().Reverse().Take(50), first.Runs.Select(run => run.Id));
        Assert.Equal([runs[0]], second.Runs.Select(run => run.Id));
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task ARunWhoseInputOrResultCantBeReadIsShownWithoutThem()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host);
        var id = Guid.NewGuid();
        test.Runs.Save(user.Id, new AgentRunRecord(id, AgentJobKinds.Run, 1, WorkItemStatus.Completed, 1, "Completed.",
            AgentUnitHost.Now, AgentUnitHost.Now) { CompletedAt = AgentUnitHost.Now, InputJson = null }, resultJson: "{not json");

        // Act
        var detail = await user.Agents.History.ReadAsync(id, default);

        // Assert
        Assert.NotNull(detail);
        Assert.Equal((null, null, WorkItemStatus.Completed), (detail.Run.Definition, detail.Run.Revision, detail.Run.Status));
        Assert.Equal(("Unavailable", null), (detail.Result!.Revision, detail.Result.Text));
        Assert.Empty(detail.Result.Sources);
    }

    [Fact]
    public async Task TheLastSuccessIsFoundBehindManyNewerSuccessesOfOtherAgents()
    {
        // Arrange
        var other = AgentUnitHost.Agent with { Id = "test.other", Title = "Other agent" };
        var test = new AgentUnitHost { BuiltIns = [Agent, other] };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, new ScriptedChatClient(
            ["The good result.", .. Enumerable.Repeat<object>("Another agent's result.", 20), new InvalidOperationException("Outage.")]));
        await RunAsync(test, jobs, await StartAsync(user));
        for (var i = 0; i < 20; i++)
        {
            await RunAsync(test, jobs, await StartAsync(user, other));
        }
        var failed = await StartAsync(user);
        await RunAsync(test, jobs, failed);

        // Act
        var detail = await user.Agents.History.ReadAsync(failed, default);

        // Assert
        Assert.Equal("The good result.", detail!.LastSuccessful!.Text);
    }

    [Fact]
    public async Task ARecentLastSuccessIsFoundWithoutReadingTheWholeHistory()
    {
        // Arrange
        var reads = new List<int>();
        var test = new AgentUnitHost { DecorateRuns = inner => new CountingReads(inner, reads) };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, new ScriptedChatClient(
            [.. Enumerable.Repeat<object>("The good result.", 40), new InvalidOperationException("Outage.")]));
        for (var i = 0; i < 40; i++)
        {
            await RunAsync(test, jobs, await StartAsync(user));
        }
        var failed = await StartAsync(user);
        await RunAsync(test, jobs, failed);

        // Act
        var detail = await user.Agents.History.ReadAsync(failed, default);

        // Assert
        Assert.Equal("The good result.", detail!.LastSuccessful!.Text);
        Assert.InRange(Assert.Single(reads), 1, 16);
    }

    private static async Task<Guid> StartAsync(TayOsTestHost.OpenedUser user, BuiltInAgentDefinition? agent = null)
    {
        agent ??= Agent;
        var start = await user.Agents.BuiltIn.StartAsync(agent.Id, agent.Version, new Dictionary<string, string>(), true, default);
        return start.RunId ?? throw new InvalidOperationException(start.Error);
    }

    // Each run completes a minute after the previous one.
    private static async Task RunAsync(AgentUnitHost test, AgentJobs jobs, Guid run)
    {
        test.Time.Advance(TimeSpan.FromMinutes(1));
        await jobs.RunAsync(run);
    }

    // Records how many runs each batch read of saved runs asked for.
    private sealed class CountingReads(IAgentRunRecordStore inner, List<int> reads) : IAgentRunRecordStore
    {
        public Task<IReadOnlyList<AgentRunRecord>> ListAsync(ITayOsUser user, IReadOnlyCollection<JobKind> kinds, long? beforeSequence,
            int limit, CancellationToken ct) => inner.ListAsync(user, kinds, beforeSequence, limit, ct);

        public Task<AgentRunRecord?> FindAsync(ITayOsUser user, Guid id, IReadOnlyCollection<JobKind> kinds, CancellationToken ct) =>
            inner.FindAsync(user, id, kinds, ct);

        public Task<IReadOnlyList<Guid>> ListCompletedAsync(ITayOsUser user, JobKind kind, CancellationToken ct) =>
            inner.ListCompletedAsync(user, kind, ct);

        public Task<IReadOnlyList<AgentRunRecord>> ReadAsync(ITayOsUser user, IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            reads.Add(ids.Count);
            return inner.ReadAsync(user, ids, ct);
        }

        public Task<string?> ReadResultAsync(ITayOsUser user, Guid id, CancellationToken ct) => inner.ReadResultAsync(user, id, ct);
    }
}
