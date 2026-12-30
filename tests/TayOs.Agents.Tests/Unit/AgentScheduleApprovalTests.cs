using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentScheduleApprovalTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("1")]
    public async Task EnablingAfterTheAgentGainedImageAccessNeedsAReviewOfItsNewRevision(string? reviewed)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new(owner, new AgentFeedResource(Guid.NewGuid())), ImageTool = true };
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host, ownerId: owner);
        var schedule = await ScheduleCameraAgentThenAllowImagesAsync(user);

        // Act
        var error = await Record.ExceptionAsync(() =>
            user.Agents.Schedules.EnableAsync(schedule.Id!.Value, schedule.Revision!.Value, true, default, reviewed));

        // Assert
        Assert.IsType<AgentScheduleException>(error);
        Assert.False(Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules).Enabled);
    }

    [Fact]
    public async Task EnablingWithTheReviewedImageRevisionEnablesTheSchedule()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new(owner, new AgentFeedResource(Guid.NewGuid())), ImageTool = true };
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host, ownerId: owner);
        var schedule = await ScheduleCameraAgentThenAllowImagesAsync(user);

        // Act
        await user.Agents.Schedules.EnableAsync(schedule.Id!.Value, schedule.Revision!.Value, true, default, "2");

        // Assert
        var page = await user.Agents.Schedules.LoadAsync(default);
        var choice = page.Agents.Single(agent => agent.Title == "Camera check");
        Assert.Equal((true, "2"), (choice.ViewsImages, choice.Revision));
        Assert.True(Assert.Single(page.Schedules).Enabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APinnedSubagentsImageAccessNeedsTheParentsReviewedRevisionToEnableItsSchedule(bool reviewed)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new(owner, new AgentFeedResource(Guid.NewGuid())), ImageTool = true };
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host, ownerId: owner);
        var agents = user.Agents.PrivateAgents;
        var source = await ImageSourceAsync(user);
        await agents.SaveAsync(new(null, null, "Camera check", "Describe the camera.",
            [new(TestAgentTools.FeedImage, true, source) { AllowImages = true }]), default);
        var child = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        await agents.SaveAsync(new(null, null, "Commute", "Ask the camera agent.", [])
        {
            Subagents = [new("camera_check", "Describes the camera.", $"private:{child.Id!.Value:N}", "1")]
        }, default);
        var choice = (await user.Agents.Schedules.LoadAsync(default)).Agents.Single(agent => agent.Title == "Commute");
        await user.Agents.Schedules.SaveAsync(new(null, null, choice.Key, "0 9 * * *", "UTC", new Dictionary<string, string>()), default);
        var schedule = Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules).Draft;

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.Schedules.EnableAsync(schedule.Id!.Value, schedule.Revision!.Value,
            true, default, reviewed ? choice.Revision : null));

        // Assert
        var parent = (await agents.LoadAsync(default)).Agents.Single(card => card.Draft.Title == "Commute");
        Assert.Equal((true, true, true), (parent.ViewsImages, choice.ViewsImages, parent.Draft.Tools.Count == 0));
        Assert.Equal(reviewed ? null : typeof(AgentScheduleException), error?.GetType());
        Assert.Equal(reviewed, Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules).Enabled);
    }

    [Fact]
    public async Task ArchivingAnAgentPausesDirectAndTransitiveSchedulesButNotUnrelatedOnes()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host);
        var agents = user.Agents.PrivateAgents;
        var leaf = await SavePrivateAsync(agents, "Leaf");
        var parent = await SavePrivateAsync(agents, "Parent");
        var root = await SavePrivateAsync(agents, "Root");
        var unrelated = await SavePrivateAsync(agents, "Unrelated");
        var scheduledOnly = await SavePrivateAsync(agents, "Scheduled only", Pin("leaf", leaf));
        foreach (var agent in new[] { leaf, parent, root, unrelated, scheduledOnly })
        {
            await EnableAsync(user, $"private:{agent.Id!.Value:N}");
        }
        await agents.SaveAsync(parent with { Subagents = [Pin("leaf", leaf)] }, default);
        await agents.SaveAsync(root with { Subagents = [Pin("parent", parent with { Revision = 2 })] }, default);
        // The schedule still saves the run that pinned the leaf, though the agent no longer does.
        await agents.SaveAsync(scheduledOnly with { Subagents = [] }, default);
        var dependents = (await agents.LoadAsync(default)).Agents.Single(agent => agent.Draft.Id == leaf.Id).ArchiveDependents;
        var published = host.Changes.Published.Count;

        // Act
        await agents.ArchiveAsync(leaf.Id!.Value, leaf.Revision!.Value, default);

        // Assert
        Assert.Equal(["Parent", "Root", "Scheduled only"], dependents);
        var page = await user.Agents.Schedules.LoadAsync(default);
        Assert.Equal("Unrelated", Assert.Single(page.Schedules, schedule => schedule.Enabled).AgentTitle);
        Assert.All(page.Schedules.Where(schedule => schedule.AgentTitle is "Parent" or "Root" or "Scheduled only"), schedule =>
        {
            Assert.False(schedule.Enabled);
            Assert.Equal(3, schedule.Draft.Revision);
            Assert.Contains("pinned subagent was archived", schedule.Error, StringComparison.Ordinal);
        });
        Assert.Equal("Paused because the agent was archived.",
            page.Schedules.Single(schedule => schedule.AgentTitle == "Leaf (archived)").Error);
        var rootState = Assert.Single((await agents.LoadAsync(default)).Agents.Single(agent => agent.Draft.Id == root.Id).Subagents);
        Assert.Equal((AgentSubagentStatus.NeedsReview, false), (rootState.Status, rootState.Unavailable));
        Assert.True(Assert.Single(rootState.Subagents).Unavailable);
        var changes = host.Changes.Published.Skip(published).ToArray();
        Assert.Equal(2, changes.Length);
        Assert.Contains((user.Id, ChangeTopic.AgentDefinitions), changes);
        Assert.Contains((user.Id, ChangeTopic.AgentSchedules), changes);
    }

    private static async Task<string> ImageSourceAsync(TayOsTestHost.OpenedUser user) =>
        Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Tools.Single(tool => tool.Id == TestAgentTools.FeedImage)
            .Options).Value;

    // The owner schedules revision 1, which can't view images, and then lets the agent view them in revision 2.
    private static async Task<AgentScheduleDraft> ScheduleCameraAgentThenAllowImagesAsync(TayOsTestHost.OpenedUser user)
    {
        var agents = user.Agents.PrivateAgents;
        await agents.SaveAsync(new(null, null, "Camera check", "Describe the camera.",
            [new(TestAgentTools.FeedImage, true, await ImageSourceAsync(user))]), default);
        var saved = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        var choice = (await user.Agents.Schedules.LoadAsync(default)).Agents.Single(agent => agent.Title == "Camera check");
        await user.Agents.Schedules.SaveAsync(new(null, null, choice.Key, "0 9 * * *", "UTC", new Dictionary<string, string>()), default);
        await agents.SaveAsync(saved with { Tools = [saved.Tools[0] with { AllowImages = true }] }, default);
        return Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules).Draft;
    }

    private static async Task EnableAsync(TayOsTestHost.OpenedUser user, string agentKey)
    {
        var schedules = user.Agents.Schedules;
        await schedules.SaveAsync(new(null, null, agentKey, "* * * * *", "UTC", new Dictionary<string, string>()), default);
        var draft = (await schedules.LoadAsync(default)).Schedules.Single(schedule => schedule.Draft.AgentKey == agentKey).Draft;
        await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, true, default);
    }

    private static async Task<PrivateAgentDraft> SavePrivateAsync(IPrivateAgents agents, string title, params AgentSubagentDraft[] pins)
    {
        await agents.SaveAsync(new(null, null, title, "Do a task.", []) { Subagents = pins }, default);
        return (await agents.LoadAsync(default)).Agents.Single(agent => agent.Draft.Title == title).Draft;
    }

    private static AgentSubagentDraft Pin(string name, PrivateAgentDraft target) =>
        new(name, "Delegate a focused task.", $"private:{target.Id!.Value:N}",
            target.Revision!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
