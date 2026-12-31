using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentScheduleDispatchTests
{
    private static readonly BuiltInAgentDefinition FeedAgent = new("test.scheduled", "1", "Scheduled read", "Synthetic agent.",
        "Read the feed.", [new(TestAgentTools.Feed, true)]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APausedScheduleOrOneEnabledAtTheTickDoesNotDispatchThatTick(bool enableAtTick)
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await OpenAsync(test, host);
        var schedules = user.Agents.Schedules;
        await schedules.SaveAsync(new(null, null, AgentUnitHost.AgentKey, "0 9 * * *", "America/Los_Angeles",
            new Dictionary<string, string>()), default);
        var draft = (await schedules.LoadAsync(default)).Schedules.Single().Draft;
        test.Time.Advance(TimeSpan.FromMinutes(5));
        if (enableAtTick)
        {
            await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, true, default);
        }

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Empty(jobs.Requests);
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal(enableAtTick, schedule.Enabled);
        Assert.Null(schedule.LastRunId);
        if (enableAtTick)
        {
            Assert.Equal("Tue 2026-12-22 09:00 (UTC-08:00)", schedule.Upcoming[0]);
        }
    }

    [Fact]
    public async Task DispatchPausesAnEnabledScheduleWithUnreadableSavedSettings()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await OpenAsync(test, host);
        var enabled = await EnableAsync(user, AgentUnitHost.AgentKey);
        await test.Schedules.UpdateAsync(user, enabled.Draft.Id!.Value, row => row with
        {
            ProtectedConfiguration = "unreadable"
        }, default);
        var unreadable = await user.Agents.Schedules.LoadAsync(default);
        test.Time.Advance(TimeSpan.FromMinutes(1));

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Contains("couldn't be read", Assert.Single(unreadable.Schedules).Error);
        var schedule = Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules);
        Assert.False(schedule.Enabled);
        Assert.Contains("Paused because this schedule's saved settings couldn't be read", schedule.Error);
        Assert.Empty(jobs.Requests);
    }

    [Fact]
    public async Task RemovingAScheduleKeepsItsDispatchedRun()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await OpenAsync(test, host);
        var schedule = await EnableAsync(user, AgentUnitHost.AgentKey);
        test.Time.Advance(TimeSpan.FromMinutes(1));
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);
        var run = jobs.Queued.Single();
        var schedules = user.Agents.Schedules;

        // Act
        await schedules.RemoveAsync(schedule.Draft.Id!.Value, schedule.Draft.Revision!.Value, default);

        // Assert
        Assert.Empty((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal(run, Assert.Single((await user.Agents.History.ListAsync(null, default)).Runs).Id);
    }

    [Fact]
    public async Task ADueScheduleQueuesOneScheduledRunOfItsAgent()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await OpenAsync(test, host);
        await EnableAsync(user, AgentUnitHost.AgentKey);
        test.Time.Advance(TimeSpan.FromMinutes(1));

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Equal(AgentJobKinds.Run, Assert.Single(jobs.Requests).Kind);
        var run = Assert.Single((await user.Agents.History.ListAsync(null, default)).Runs);
        Assert.Equal((AgentUnitHost.Agent.Title, "Scheduled"), (run.Definition, run.Trigger));
        Assert.True(Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules).Enabled);
    }

    [Fact]
    public async Task EditingAnEnabledSchedulePausesItSoItsNextTickQueuesNothing()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await OpenAsync(test, host);
        var enabled = await EnableAsync(user, AgentUnitHost.AgentKey);
        await user.Agents.Schedules.SaveAsync(enabled.Draft with { Cron = "*/2 * * * *" }, default);
        test.Time.Advance(TimeSpan.FromDays(1));

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Empty(jobs.Requests);
        var edited = Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules);
        Assert.Equal((false, "*/2 * * * *"), (edited.Enabled, edited.Draft.Cron));
    }

    [Fact]
    public async Task PausingAScheduleStopsItsLaterTicks()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await OpenAsync(test, host);
        var enabled = await EnableAsync(user, AgentUnitHost.AgentKey);
        await user.Agents.Schedules.PauseAsync(enabled.Draft.Id!.Value, enabled.Draft.Revision!.Value, default);
        test.Time.Advance(TimeSpan.FromDays(2));

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Empty(jobs.Requests);
        Assert.False(Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules).Enabled);
    }

    [Fact]
    public async Task ReplacingASourceGrantAfterEnablingPausesTheScheduleWithAnActionableError()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var sources = new TestSources(owner, new AgentFeedResource(Guid.NewGuid()));
        var test = new AgentUnitHost { BuiltIns = [FeedAgent], Sources = sources };
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host, ownerId: owner);
        var choice = (await user.Agents.Schedules.LoadAsync(default)).Agents.Single(agent => agent.Key == $"builtin|{FeedAgent.Id}|{FeedAgent.Version}");
        var source = Assert.Single(Assert.Single(choice.Sources).Options).Value;
        await EnableAsync(user, choice.Key, new Dictionary<string, string> { [TestAgentTools.Feed] = source });
        sources.Revision = Guid.NewGuid();
        test.Time.Advance(TimeSpan.FromMinutes(1));

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        var revoked = Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules);
        Assert.False(revoked.Enabled);
        Assert.Contains("no longer has access to a selected source", revoked.Error, StringComparison.Ordinal);
        Assert.Empty((await user.Agents.History.ListAsync(null, default)).Runs);
        Assert.Empty(sources.Reads);
    }

    [Fact]
    public async Task AddingAPinnedChildPausesAnEnabledScheduleUntilItsNewTreeIsApproved()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await OpenAsync(test, host);
        var agents = user.Agents.PrivateAgents;
        var child = await SavePrivateAsync(agents, "Child");
        var root = await SavePrivateAsync(agents, "Root");
        await EnableAsync(user, $"private:{root.Id!.Value:N}");
        await agents.SaveAsync(root with { Subagents = [Pin("child", child)] }, default);
        // Admission compares the saved tree with the current one in the owner transaction, which PostgreSQL tests
        // cover; here it reports the stale tree as it does there.
        jobs.Reject = _ => new JobFailedException("agent_definition_stale", "The agent changed.");
        test.Time.Advance(TimeSpan.FromMinutes(1));

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        var paused = Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules);
        Assert.False(paused.Enabled);
        Assert.Contains("Paused because the agent changed.", paused.Error, StringComparison.Ordinal);
        Assert.Equal(["root", "root/child"], paused.ApprovalNodes.Select(node => node.Path));
        Assert.Empty((await user.Agents.History.ListAsync(null, default)).Runs);
    }

    private static async Task<(TayOsTestHost.OpenedUser User, AgentJobs Jobs)> OpenAsync(AgentUnitHost test, TayOsTestHost host)
    {
        var (user, jobs) = await test.OpenAsync(host);
        // A cron run's admission checks its schedule slot in the owner transaction, which PostgreSQL tests cover.
        jobs.Admit = false;
        return (user, jobs);
    }

    private static async Task<AgentScheduleCard> EnableAsync(TayOsTestHost.OpenedUser user, string agentKey,
        Dictionary<string, string>? sources = null)
    {
        var schedules = user.Agents.Schedules;
        await schedules.SaveAsync(new(null, null, agentKey, "* * * * *", "UTC", sources ?? []), default);
        var draft = Assert.Single((await schedules.LoadAsync(default)).Schedules).Draft;
        await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, true, default);
        return Assert.Single((await schedules.LoadAsync(default)).Schedules);
    }

    private static async Task<PrivateAgentDraft> SavePrivateAsync(IPrivateAgents agents, string title)
    {
        await agents.SaveAsync(new(null, null, title, "Do a task.", []), default);
        return (await agents.LoadAsync(default)).Agents.Single(agent => agent.Draft.Title == title).Draft;
    }

    private static AgentSubagentDraft Pin(string name, PrivateAgentDraft target) =>
        new(name, "Delegate a focused task.", $"private:{target.Id!.Value:N}",
            target.Revision!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
