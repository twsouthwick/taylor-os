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
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host,
            new ScriptedChatClient("The good result.", new InvalidOperationException("Synthetic outage.")));
        await jobs.RunAsync(await StartAsync(user));
        var failed = await StartAsync(user);
        await jobs.RunAsync(failed);

        // Act
        var detail = await user.Agents.History.ReadAsync(failed, default);

        // Assert
        Assert.NotNull(detail);
        Assert.Equal(WorkItemStatus.Failed, detail.Run.Status);
        Assert.Contains("Copilot couldn't complete this job.", detail.Run.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic outage", detail.Run.Message, StringComparison.Ordinal);
        Assert.Null(detail.Result);
        Assert.Equal("The good result.", detail.LastSuccessful!.Text);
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

    private static async Task<Guid> StartAsync(TayOsTestHost.OpenedUser user)
    {
        var start = await user.Agents.BuiltIn.StartAsync(Agent.Id, Agent.Version, new Dictionary<string, string>(), true, default);
        return start.RunId ?? throw new InvalidOperationException(start.Error);
    }
}
